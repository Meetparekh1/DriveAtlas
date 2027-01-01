using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

public sealed partial class CatalogueRepository
{
    private static readonly Dictionary<string,string> ExtensionCategory=new(StringComparer.OrdinalIgnoreCase)
    {
        ["mp4"]="Videos",["mkv"]="Videos",["avi"]="Videos",["mov"]="Videos",["wmv"]="Videos",["webm"]="Videos",["flv"]="Videos",["m4v"]="Videos",
        ["jpg"]="Photos",["jpeg"]="Photos",["png"]="Photos",["gif"]="Photos",["webp"]="Photos",["bmp"]="Photos",["tiff"]="Photos",["heic"]="Photos",["raw"]="Photos",["cr2"]="Photos",["nef"]="Photos",["arw"]="Photos",["dng"]="Photos",["psd"]="Photos",["psb"]="Photos",
        ["mp3"]="Audio",["flac"]="Audio",["wav"]="Audio",["aac"]="Audio",["ogg"]="Audio",["m4a"]="Audio",["wma"]="Audio",["opus"]="Audio",
        ["pdf"]="Documents",["doc"]="Documents",["docx"]="Documents",["xls"]="Documents",["xlsx"]="Documents",["ppt"]="Documents",["pptx"]="Documents",["txt"]="Documents",["md"]="Documents",["csv"]="Documents",["rtf"]="Documents",
        ["zip"]="Archives",["rar"]="Archives",["7z"]="Archives",["tar"]="Archives",["gz"]="Archives",["bz2"]="Archives",["xz"]="Archives",["iso"]="Archives",
        ["cs"]="Code",["js"]="Code",["ts"]="Code",["tsx"]="Code",["jsx"]="Code",["py"]="Code",["java"]="Code",["cpp"]="Code",["c"]="Code",["h"]="Code",["go"]="Code",["rs"]="Code",["json"]="Code",["xml"]="Code",["yaml"]="Code",["yml"]="Code",["sql"]="Code",["html"]="Code",["css"]="Code"
    };

    public Task<StorageAnalysisResult> AnalyzeStorageAsync(Guid? driveId,string? volumeKey,bool excludeSystemFiles,
        CancellationToken token)=>Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        using var lease=OpenReadOnly(token);
        var connection=lease.Connection;
        var categories=new Dictionary<string,(long Count,long Bytes)>(StringComparer.Ordinal)
        {
            ["Videos"]=(0,0),["Photos"]=(0,0),["Audio"]=(0,0),["Documents"]=(0,0),["Archives"]=(0,0),["Code"]=(0,0),["Other"]=(0,0)
        };
        long totalBytes=0, totalFiles=0, totalFolders=0;

        // 1. Load folder hierarchy and aggregate file sizes per parent folder.
        var folders=new Dictionary<long,(long? ParentId,string Name,long RootId)>();
        var rootLabels=new Dictionary<long,string>();
        using(var rootCmd=connection.CreateCommand())
        {
            rootCmd.CommandText="""
                SELECT r.id,v.label,v.last_mount_point
                FROM catalogue_roots r
                JOIN indexed_volumes v ON v.drive_id=r.drive_id AND v.volume_key=r.volume_key
                WHERE ($drive IS NULL OR r.drive_id=$drive)
                  AND ($volume IS NULL OR r.volume_key=$volume);
                """;
            rootCmd.Parameters.AddWithValue("$drive",driveId is null?DBNull.Value:driveId.Value.ToString());
            rootCmd.Parameters.AddWithValue("$volume",string.IsNullOrWhiteSpace(volumeKey)?DBNull.Value:volumeKey);
            using var rr=rootCmd.ExecuteReader();
            while(rr.Read())
            {
                var rawLabel=rr.GetString(1).Trim();
                var mount=rr.GetString(2).Trim().TrimEnd('\\');
                var label=string.IsNullOrWhiteSpace(rawLabel)
                    ? mount
                    : !string.IsNullOrWhiteSpace(mount) ? $"{mount} {rawLabel}" : rawLabel;
                rootLabels[rr.GetInt64(0)]=label;
            }
        }
        if(rootLabels.Count==0)
            return new StorageAnalysisResult(0,0,0,[],[],[]);

        using(var folderCmd=connection.CreateCommand())
        {
            folderCmd.CommandText="""
                SELECT n.id,n.parent_id,n.name,n.root_id
                FROM catalogue_nodes n
                JOIN catalogue_roots r ON r.id=n.root_id
                WHERE n.generation=r.active_generation
                  AND n.kind=1
                  AND ($drive IS NULL OR r.drive_id=$drive)
                  AND ($volume IS NULL OR r.volume_key=$volume);
                """;
            folderCmd.Parameters.AddWithValue("$drive",driveId is null?DBNull.Value:driveId.Value.ToString());
            folderCmd.Parameters.AddWithValue("$volume",string.IsNullOrWhiteSpace(volumeKey)?DBNull.Value:volumeKey);
            using var fr=folderCmd.ExecuteReader();
            while(fr.Read())
            {
                token.ThrowIfCancellationRequested();
                var name=fr.GetString(2);
                if(excludeSystemFiles && SystemFileFilter.IsExcludedEntry(name,name,CatalogueItemKind.Folder))
                    continue;
                folders[fr.GetInt64(0)]=(fr.IsDBNull(1)?null:fr.GetInt64(1),name,fr.GetInt64(3));
                totalFolders++;
            }
        }

        var directFolderStats=new Dictionary<long,(long Bytes,long Files)>();
        using(var fileCmd=connection.CreateCommand())
        {
            fileCmd.CommandText="""
                SELECT n.parent_id,n.name,n.size
                FROM catalogue_nodes n
                JOIN catalogue_roots r ON r.id=n.root_id
                WHERE n.generation=r.active_generation
                  AND n.kind=0
                  AND ($drive IS NULL OR r.drive_id=$drive)
                  AND ($volume IS NULL OR r.volume_key=$volume);
                """;
            fileCmd.Parameters.AddWithValue("$drive",driveId is null?DBNull.Value:driveId.Value.ToString());
            fileCmd.Parameters.AddWithValue("$volume",string.IsNullOrWhiteSpace(volumeKey)?DBNull.Value:volumeKey);
            using var cr=fileCmd.ExecuteReader();
            while(cr.Read())
            {
                token.ThrowIfCancellationRequested();
                long? parentId=cr.IsDBNull(0)?null:cr.GetInt64(0);
                var name=cr.GetString(1);
                var size=Math.Max(0,cr.GetInt64(2));
                if(excludeSystemFiles && SystemFileFilter.IsExcludedEntry(name,name,CatalogueItemKind.File))
                    continue;
                totalFiles++;
                totalBytes+=size;
                var ext=Path.GetExtension(name).TrimStart('.');
                var cat=ExtensionCategory.TryGetValue(ext,out var mapped)?mapped:"Other";
                var cur=categories[cat];
                categories[cat]=(cur.Count+1,cur.Bytes+size);
                if(parentId is { } pid && folders.ContainsKey(pid))
                {
                    var d=directFolderStats.GetValueOrDefault(pid);
                    directFolderStats[pid]=(d.Bytes+size,d.Files+1);
                }
            }
        }

        // Bottom-up rollup from direct folder stats to top-level / largest folders.
        var totalFolderStats=new Dictionary<long,(long Bytes,long Files)>(directFolderStats);
        foreach(var (fid,stat) in directFolderStats)
        {
            var curParent=folders[fid].ParentId;
            var guard=0;
            while(curParent is { } pid && folders.TryGetValue(pid,out var pinfo) && guard++<256)
            {
                var agg=totalFolderStats.GetValueOrDefault(pid);
                totalFolderStats[pid]=(agg.Bytes+stat.Bytes,agg.Files+stat.Files);
                curParent=pinfo.ParentId;
            }
        }

        // Prefer top-level or high-impact folders (depth <= 2) so results are actionable.
        string BuildFolderPath(long id)
        {
            var parts=new Stack<string>();
            long? cur=id;
            var guard=0;
            while(cur is { } cid && folders.TryGetValue(cid,out var info) && guard++<256)
            {
                parts.Push(info.Name);
                cur=info.ParentId;
            }
            return string.Join('/',parts);
        }

        var topFolders=totalFolderStats
            .Where(kv=>folders[kv.Key].ParentId is null || folders.TryGetValue(folders[kv.Key].ParentId!.Value,out var p) && p.ParentId is null)
            .OrderByDescending(kv=>kv.Value.Bytes)
            .Take(30)
            .Select(kv=>
            {
                var info=folders[kv.Key];
                var prefix=driveId is null && rootLabels.TryGetValue(info.RootId,out var lbl)?$"[{lbl}] ":"";
                return new StorageFolderStat(prefix+info.Name,BuildFolderPath(kv.Key),kv.Value.Bytes,kv.Value.Files);
            })
            .ToList();

        // 2. Largest files (top 50).
        var largestFiles=new List<CatalogueResult>();
        using(var largeCmd=connection.CreateCommand())
        {
            largeCmd.CommandText="""
                WITH RECURSIVE top_files AS (
                    SELECT n.id,n.parent_id,r.drive_id,r.volume_key,n.name,n.kind,n.size,n.modified_at,n.detail
                    FROM catalogue_nodes n
                    JOIN catalogue_roots r ON r.id=n.root_id
                    WHERE n.generation=r.active_generation
                      AND n.kind=0
                      AND ($drive IS NULL OR r.drive_id=$drive)
                      AND ($volume IS NULL OR r.volume_key=$volume)
                    ORDER BY n.size DESC
                    LIMIT 250
                ), paths(start_id,id,parent_id,path) AS (
                    SELECT id,id,parent_id,name FROM top_files
                    UNION ALL
                    SELECT p.start_id,n.id,n.parent_id,n.name||'/'||p.path
                    FROM paths p JOIN catalogue_nodes n ON n.id=p.parent_id
                )
                SELECT t.drive_id,t.volume_key,
                       COALESCE((SELECT path FROM paths WHERE start_id=t.id AND parent_id IS NULL LIMIT 1),t.name),
                       t.name,t.kind,t.size,t.modified_at,d.name,v.label,v.last_mount_point,v.indexed_at,t.detail,t.id
                FROM top_files t
                JOIN drives d ON d.id=t.drive_id
                JOIN indexed_volumes v ON v.drive_id=t.drive_id AND v.volume_key=t.volume_key
                ORDER BY t.size DESC;
                """;
            largeCmd.Parameters.AddWithValue("$drive",driveId is null?DBNull.Value:driveId.Value.ToString());
            largeCmd.Parameters.AddWithValue("$volume",string.IsNullOrWhiteSpace(volumeKey)?DBNull.Value:volumeKey);
            using var lr=largeCmd.ExecuteReader();
            while(lr.Read() && largestFiles.Count<50)
            {
                token.ThrowIfCancellationRequested();
                var relative=lr.GetString(2);
                var name=lr.GetString(3);
                if(excludeSystemFiles && SystemFileFilter.IsExcludedEntry(name,relative,CatalogueItemKind.File))
                    continue;
                var entry=new CatalogueEntry(Guid.Parse(lr.GetString(0)),lr.GetString(1),relative,
                    ParentOf(relative),name,Path.GetExtension(name),(CatalogueItemKind)lr.GetInt32(4),
                    lr.GetInt64(5),DateTimeOffset.FromUnixTimeSeconds(lr.GetInt64(6)),lr.IsDBNull(11)?null:lr.GetString(11));
                largestFiles.Add(new(entry,lr.GetString(7),lr.GetString(8),lr.GetString(9),ParseDate(lr.GetString(10)),lr.GetInt64(12),0));
            }
        }

        var orderedCategories=categories
            .Select(kv=>new StorageCategoryBreakdown(kv.Key,kv.Value.Count,kv.Value.Bytes))
            .Where(c=>c.FileCount>0)
            .OrderByDescending(c=>c.TotalBytes)
            .ToList();

        return new StorageAnalysisResult(totalBytes,totalFiles,totalFolders,orderedCategories,topFolders,largestFiles);
    },token);
}
