using Microsoft.Data.Sqlite;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

public sealed partial class CatalogueRepository
{
    public Task UpdateScanPolicyAsync(IReadOnlySet<string> exclusions,CancellationToken token)=>WriteAsync(connection =>
    {
        using var tx=connection.BeginTransaction();
        using var command=connection.CreateCommand(); command.Transaction=tx;
        command.CommandText="""
            INSERT INTO scan_policy(id,signature) VALUES(1,$signature)
            ON CONFLICT(id) DO UPDATE SET signature=excluded.signature WHERE signature<>excluded.signature;
            """;
        command.Parameters.AddWithValue("$signature",string.Join('\n',exclusions.Select(name=>name.ToUpperInvariant()).Order(StringComparer.Ordinal)));
        if(command.ExecuteNonQuery()>0)
        {
            using var invalidate=connection.CreateCommand(); invalidate.Transaction=tx;
            invalidate.CommandText="DELETE FROM usn_checkpoints;";
            invalidate.ExecuteNonQuery();
        }
        tx.Commit();
        return Task.CompletedTask;
    },token);
    private static bool HasPreviouslyIndexedFailure(SqliteConnection connection,SqliteTransaction tx,long root,
        long generation,HashSet<string> paths,CancellationToken token)
    {
        if(paths.Contains(".")) return true;
        using var command=connection.CreateCommand(); command.Transaction=tx;
        command.CommandText="""
            SELECT id,kind FROM catalogue_nodes WHERE root_id=$root AND generation=$generation
              AND parent_id IS $parent AND name=$name COLLATE NOCASE
            ORDER BY name=$name DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$root",root); command.Parameters.AddWithValue("$generation",generation);
        var parent=command.Parameters.Add("$parent",SqliteType.Integer);
        var name=command.Parameters.Add("$name",SqliteType.Text);
        foreach(var path in paths)
        {
            token.ThrowIfCancellationRequested();
            long? id=null;
            var kind=CatalogueItemKind.Issue;
            foreach(var segment in path.Split('/'))
            {
                parent.Value=(object?)id??DBNull.Value;
                name.Value=segment;
                using var reader=command.ExecuteReader();
                if(!reader.Read()) { kind=CatalogueItemKind.Issue; break; }
                id=reader.GetInt64(0);
                kind=(CatalogueItemKind)reader.GetInt32(1);
            }
            if(kind!=CatalogueItemKind.Issue) return true;
        }
        return false;
    }

    public Task<UsnCheckpoint?> LoadUsnCheckpointAsync(IndexedVolume volume,CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        using var lease=OpenReadOnly();
        var connection=lease.Connection;
        using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT c.journal_id,c.next_usn FROM usn_checkpoints c JOIN catalogue_roots r ON r.id=c.root_id
            WHERE r.drive_id=$drive AND r.volume_key=$volume AND c.generation=r.active_generation AND r.pending_generation IS NULL;
            """;
        BindVolume(command,volume);
        using var reader=command.ExecuteReader();
        return reader.Read()?new UsnCheckpoint(reader.GetInt64(0),reader.GetInt64(1)):null;
    },token);

    public async Task<bool> ApplyUsnChangesAsync(IndexedVolume volume,UsnCheckpoint expected,UsnChanges changes,CancellationToken token)
    {
        var applied=false;
        await WriteAsync(connection =>
        {
            using var tx=connection.BeginTransaction();
            using var root=connection.CreateCommand(); root.Transaction=tx;
            root.CommandText="""
                SELECT r.id,r.active_generation FROM catalogue_roots r JOIN usn_checkpoints c ON c.root_id=r.id
                WHERE r.drive_id=$drive AND r.volume_key=$volume AND r.pending_generation IS NULL
                  AND c.generation=r.active_generation AND c.journal_id=$journal AND c.next_usn=$usn;
                """;
            BindVolume(root,volume);
            root.Parameters.AddWithValue("$journal",expected.JournalId);
            root.Parameters.AddWithValue("$usn",expected.NextUsn);
            long rootId,generation;
            using(var reader=root.ExecuteReader())
            {
                if(!reader.Read()) return Task.CompletedTask;
                rootId=reader.GetInt64(0); generation=reader.GetInt64(1);
            }

            using var find=connection.CreateCommand(); find.Transaction=tx;
            find.CommandText="""
                SELECT id,kind FROM catalogue_nodes WHERE root_id=$root AND generation=$generation
                    AND parent_id IS $parent AND name=$name COLLATE NOCASE AND name=$name COLLATE BINARY LIMIT 1;
                """;
            find.Parameters.AddWithValue("$root",rootId); find.Parameters.AddWithValue("$generation",generation);
            var parentParameter=find.Parameters.Add("$parent",SqliteType.Integer);
            var nameParameter=find.Parameters.Add("$name",SqliteType.Text);
            (long Id,CatalogueItemKind Kind)? Find(long? parent,string name)
            {
                parentParameter.Value=(object?)parent??DBNull.Value;
                nameParameter.Value=name;
                using var reader=find.ExecuteReader();
                return reader.Read()?(reader.GetInt64(0),(CatalogueItemKind)reader.GetInt32(1)):null;
            }
            var folders=new Dictionary<string,long>(StringComparer.Ordinal);
            bool Resolve(string path,out long? parent)
            {
                parent=null;
                if(path.Length==0) return true;
                if(folders.TryGetValue(path,out var cached)) { parent=cached; return true; }
                var separator=path.LastIndexOf('/');
                if(!Resolve(separator<0?string.Empty:path[..separator],out var ancestor)) return false;
                if(Find(ancestor,path[(separator+1)..]) is not { Kind:CatalogueItemKind.Folder } folder) return false;
                folders[path]=folder.Id;
                parent=folder.Id;
                return true;
            }
            long entryDelta=0;
            using var remove=connection.CreateCommand(); remove.Transaction=tx;
            remove.CommandText="DELETE FROM catalogue_nodes WHERE id=$id;";
            var removeId=remove.Parameters.Add("$id",SqliteType.Integer);
            foreach(var path in changes.Deletes)
            {
                token.ThrowIfCancellationRequested();
                var separator=path.LastIndexOf('/');
                if(!Resolve(separator<0?string.Empty:path[..separator],out var parent)) return Task.CompletedTask;
                if(Find(parent,path[(separator+1)..]) is not { } node) continue;
                if(node.Kind==CatalogueItemKind.Folder) return Task.CompletedTask;
                removeId.Value=node.Id;
                entryDelta-=remove.ExecuteNonQuery();
            }
            using var upsert=connection.CreateCommand(); upsert.Transaction=tx;
            upsert.CommandText="""
                INSERT INTO catalogue_nodes(id,root_id,parent_id,generation,name,name_norm,extension,kind,size,modified_at,detail,last_seen_scan)
                VALUES($id,$root,$parent,$generation,$name,$nameNorm,$ext,$kind,$size,$modified,$detail,$generation)
                ON CONFLICT(id) DO UPDATE SET name=excluded.name,name_norm=excluded.name_norm,extension=excluded.extension,kind=excluded.kind,size=excluded.size,modified_at=excluded.modified_at,detail=excluded.detail;
                """;
            upsert.Parameters.AddWithValue("$root",rootId); upsert.Parameters.AddWithValue("$generation",generation);
            var id=upsert.Parameters.Add("$id",SqliteType.Integer);
            var parentId=upsert.Parameters.Add("$parent",SqliteType.Integer);
            var name=upsert.Parameters.Add("$name",SqliteType.Text);
            var nameNorm=upsert.Parameters.Add("$nameNorm",SqliteType.Text);
            var ext=upsert.Parameters.Add("$ext",SqliteType.Text);
            var kind=upsert.Parameters.Add("$kind",SqliteType.Integer);
            var size=upsert.Parameters.Add("$size",SqliteType.Integer);
            var modified=upsert.Parameters.Add("$modified",SqliteType.Integer);
            var detail=upsert.Parameters.Add("$detail",SqliteType.Text);
            foreach(var entry in changes.Upserts)
            {
                token.ThrowIfCancellationRequested();
                if(!Resolve(entry.ParentPath,out var parent)) return Task.CompletedTask;
                var node=Find(parent,entry.Name);
                if((node?.Kind==CatalogueItemKind.Folder)!=(entry.Kind==CatalogueItemKind.Folder)) return Task.CompletedTask;
                var isNew=node is null;
                id.Value=(object?)node?.Id??DBNull.Value; parentId.Value=(object?)parent??DBNull.Value;
                name.Value=entry.Name; nameNorm.Value=entry.Name.ToLowerInvariant();
                ext.Value=entry.Kind==CatalogueItemKind.File?NormalizeExtension(entry.Name):string.Empty;
                kind.Value=(int)entry.Kind; size.Value=entry.Size;
                modified.Value=entry.ModifiedAt.ToUnixTimeSeconds(); detail.Value=(object?)entry.IssueDetail??DBNull.Value;
                upsert.ExecuteNonQuery();
                if(isNew) entryDelta++;
            }
            var changedPaths=changes.Deletes.Concat(changes.Upserts.Select(e=>e.RelativePath)).Distinct(StringComparer.Ordinal).ToList();
            const int deleteBatchSize=500;
            for(var i=0;i<changedPaths.Count;i+=deleteBatchSize)
            {
                token.ThrowIfCancellationRequested();
                var batchCount=Math.Min(deleteBatchSize,changedPaths.Count-i);
                using var invalidate=connection.CreateCommand();
                invalidate.Transaction=tx;
                var placeholders=new string[batchCount];
                for(var j=0;j<batchCount;j++)
                {
                    var paramName=$"$p{j}";
                    placeholders[j]=paramName;
                    invalidate.Parameters.AddWithValue(paramName,changedPaths[i+j]);
                }
                BindVolume(invalidate,volume);
                invalidate.CommandText=$"DELETE FROM duplicate_verification WHERE drive_id=$drive AND volume_key=$volume AND relative_path IN ({string.Join(',',placeholders)});";
                invalidate.ExecuteNonQuery();
            }
            using var header=connection.CreateCommand(); header.Transaction=tx;
            header.CommandText="""
                UPDATE indexed_volumes SET label=$label,last_mount_point=$mount,indexed_at=$indexed,
                  entry_count=MAX(0,entry_count+$delta)
                WHERE drive_id=$drive AND volume_key=$volume;
                """;
            BindVolume(header,volume);
            header.Parameters.AddWithValue("$label",volume.Label); header.Parameters.AddWithValue("$mount",volume.LastMountPoint);
            header.Parameters.AddWithValue("$indexed",volume.IndexedAt.ToString("O"));
            header.Parameters.AddWithValue("$delta",entryDelta);
            header.ExecuteNonQuery();
            WriteUsnCheckpoint(connection,tx,rootId,generation,changes.Checkpoint);
            token.ThrowIfCancellationRequested();
            tx.Commit();
            applied=true;
            return Task.CompletedTask;
        },token);
        return applied;
    }

    private static void BindVolume(SqliteCommand command,IndexedVolume volume)
    {
        command.Parameters.AddWithValue("$drive",volume.DriveId.ToString());
        command.Parameters.AddWithValue("$volume",volume.VolumeKey);
    }

    private static void WriteUsnCheckpoint(SqliteConnection connection,SqliteTransaction tx,long root,long generation,UsnCheckpoint? checkpoint)
    {
        using var command=connection.CreateCommand(); command.Transaction=tx;
        command.Parameters.AddWithValue("$root",root);
        if(checkpoint is null) command.CommandText="DELETE FROM usn_checkpoints WHERE root_id=$root;";
        else
        {
            command.CommandText="""
                INSERT INTO usn_checkpoints(root_id,generation,journal_id,next_usn) VALUES($root,$generation,$journal,$next)
                ON CONFLICT(root_id) DO UPDATE SET generation=excluded.generation,journal_id=excluded.journal_id,next_usn=excluded.next_usn;
                """;
            command.Parameters.AddWithValue("$generation",generation);
            command.Parameters.AddWithValue("$journal",checkpoint.JournalId);
            command.Parameters.AddWithValue("$next",checkpoint.NextUsn);
        }
        command.ExecuteNonQuery();
    }
}
