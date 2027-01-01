using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

/// <summary>A bounded single writer owns mutations; readers have independent connections.</summary>
public sealed partial class CatalogueRepository : ICatalogueRepository
{
    private const int CurrentSchemaVersion=11;
    private const int ScanBatchSize=10_000;
    public const long DefaultVacuumMinFreelistBytes = 50L * 1024 * 1024;
    public const double DefaultVacuumMinFreelistRatio = 0.25;
    private const int IncrementalVacuumPages = 200;

    private readonly string _connectionString;
    private readonly string _path;
    private readonly FeatureFlags _featureFlags;
    private readonly long _vacuumMinFreelistBytes;
    private readonly double _vacuumMinFreelistRatio;
    private readonly Channel<WriteJob> _writes = Channel.CreateBounded<WriteJob>(
        new BoundedChannelOptions(8) { SingleReader=true, FullMode=BoundedChannelFullMode.Wait });
    private readonly Task _writer;
    private sealed record WriteJob(Func<SqliteConnection,Task> Action, TaskCompletionSource Completion, CancellationToken Token);
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SmartDiskHub","catalogue.db");

    public CatalogueRepository(
        string path,
        SqliteBudgetProfile? budget=null,
        Action<string>? diagnosticLog=null,
        FeatureFlags? featureFlags=null,
        long? vacuumMinFreelistBytes=null,
        double? vacuumMinFreelistRatio=null)
    {
        _path=Path.GetFullPath(path);
        _budget=budget??SqliteBudgetProfile.Balanced;
        _diagnosticLog=diagnosticLog;
        _featureFlags=featureFlags??FeatureFlags.Default;
        _vacuumMinFreelistBytes=Math.Max(0, vacuumMinFreelistBytes??DefaultVacuumMinFreelistBytes);
        _vacuumMinFreelistRatio=Math.Clamp(vacuumMinFreelistRatio??DefaultVacuumMinFreelistRatio, 0.0, 1.0);
        _poolState=CreatePoolState(_budget);
        _idleShrinkTimer=new Timer(OnIdleShrinkTimer,null,Timeout.Infinite,Timeout.Infinite);
        _connectionString=new SqliteConnectionStringBuilder { DataSource=_path,Pooling=false,DefaultTimeout=5 }.ToString();
        _writer=Task.Run(WriteLoopAsync);
    }
    private async Task WriteLoopAsync()
    {
        SqliteConnection? connection=null;
        try
        {
            await foreach(var job in _writes.Reader.ReadAllAsync())
            {
                try
                {
                    job.Token.ThrowIfCancellationRequested();
                    if(connection is null || connection.State!=System.Data.ConnectionState.Open)
                    {
                        connection?.Dispose();
                        connection=new SqliteConnection(_connectionString);
                        connection.Open();
                        connection.CreateFunction<string,string>("norm_ci",static s=>s.ToLowerInvariant(),true);
                        connection.CreateFunction<string,string>("ext_of",NormalizeExtension,true);
                        _writerBudgetGeneration=-1;
                    }
                    ApplyWriterBaselinePragmas(connection);
                    await ExecuteWithBusyRetryAsync(() => job.Action(connection),job.Token);
                    job.Completion.TrySetResult();
                    TouchActivityTimer();
                }
                catch(OperationCanceledException) { job.Completion.TrySetCanceled(job.Token); }
                catch(Exception error)
                {
                    if(connection?.State!=System.Data.ConnectionState.Open)
                    {
                        connection?.Dispose();
                        connection=null;
                    }
                    job.Completion.TrySetException(error);
                }
            }
        }
        finally
        {
            connection?.Dispose();
        }
    }
    private static async Task ExecuteWithBusyRetryAsync(Func<Task> action,CancellationToken token)
    {
        const int maxAttempts=5;
        for(var attempt=1;;attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await action();
                return;
            }
            catch(SqliteException error) when(error.SqliteErrorCode is 5 or 6 && attempt<maxAttempts)
            {
                var baseDelayMs=20*(1<<(attempt-1));
                var jitterMs=Random.Shared.Next(0,Math.Max(10,baseDelayMs/2));
                await Task.Delay(baseDelayMs+jitterMs,token);
            }
        }
    }
    private static string NormalizeExtension(string name)
    {
        var ext=Path.GetExtension(name);
        return ext.Length>1?ext[1..].ToLowerInvariant():string.Empty;
    }
    private async Task WriteAsync(Func<SqliteConnection,Task> action,CancellationToken token)
    {
        var completion=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _writes.Writer.WriteAsync(new(action,completion,token),token);
        await completion.Task;
    }
    public Task InitializeAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        return WriteAsync(connection =>
        {
            var current=DatabaseMigrationRunner.GetCurrentVersion(connection);
            if(current>CurrentSchemaVersion) throw new DatabaseVersionTooNewException("catalogue.db",current,CurrentSchemaVersion);
            if(current>0 && current<CurrentSchemaVersion) CreateMigrationBackup(connection,current,token);
            using (var checkPages = connection.CreateCommand())
            {
                checkPages.CommandText = "PRAGMA page_count;";
                if (Convert.ToInt64(checkPages.ExecuteScalar()) == 0)
                {
                    using var av = connection.CreateCommand();
                    av.CommandText = "PRAGMA auto_vacuum=INCREMENTAL;";
                    av.ExecuteNonQuery();
                }
            }
            using var wal=connection.CreateCommand();
            wal.CommandText="PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA journal_size_limit=16777216;";
            wal.ExecuteNonQuery();
            using var tx=connection.BeginTransaction();
            using var command=connection.CreateCommand();
            command.Transaction=tx;
            command.CommandText="""
                CREATE TABLE IF NOT EXISTS drives (
                    id TEXT PRIMARY KEY, name TEXT NOT NULL, evidence_json TEXT NOT NULL, last_seen TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS volumes (
                    id TEXT PRIMARY KEY, drive_id TEXT NOT NULL REFERENCES drives(id),
                    volume_guid TEXT NOT NULL, filesystem_serial TEXT NOT NULL,
                    mount_point TEXT NOT NULL, label TEXT NOT NULL, filesystem TEXT NOT NULL,
                    capacity INTEGER NOT NULL, last_seen TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_volumes_drive ON volumes(drive_id);
                CREATE TABLE IF NOT EXISTS indexed_volumes (
                    drive_id TEXT NOT NULL REFERENCES drives(id), volume_key TEXT NOT NULL,
                    label TEXT NOT NULL, last_mount_point TEXT NOT NULL, indexed_at TEXT NOT NULL,
                    entry_count INTEGER NOT NULL, PRIMARY KEY(drive_id,volume_key));
                CREATE TABLE IF NOT EXISTS catalogue_entries (
                    drive_id TEXT NOT NULL, volume_key TEXT NOT NULL, relative_path TEXT NOT NULL,
                    parent_path TEXT NOT NULL, name TEXT NOT NULL, extension TEXT NOT NULL,
                    kind INTEGER NOT NULL, size INTEGER NOT NULL, modified_at TEXT NOT NULL,
                    PRIMARY KEY(drive_id,volume_key,relative_path),
                    FOREIGN KEY(drive_id,volume_key) REFERENCES indexed_volumes(drive_id,volume_key));
                CREATE INDEX IF NOT EXISTS ix_entries_parent ON catalogue_entries(drive_id,volume_key,parent_path);
                CREATE TABLE IF NOT EXISTS catalogue_roots (
                    id INTEGER PRIMARY KEY, drive_id TEXT NOT NULL, volume_key TEXT NOT NULL,
                    active_generation INTEGER NOT NULL DEFAULT 0, pending_generation INTEGER,
                    UNIQUE(drive_id,volume_key));
                CREATE TABLE IF NOT EXISTS catalogue_nodes (
                    id INTEGER PRIMARY KEY, root_id INTEGER NOT NULL REFERENCES catalogue_roots(id) ON DELETE CASCADE,
                    parent_id INTEGER REFERENCES catalogue_nodes(id) ON DELETE CASCADE,
                    generation INTEGER NOT NULL, name TEXT NOT NULL, name_norm TEXT NOT NULL DEFAULT '',
                    extension TEXT NOT NULL DEFAULT '',
                    kind INTEGER NOT NULL, size INTEGER NOT NULL, modified_at INTEGER NOT NULL, detail TEXT);
                DROP INDEX IF EXISTS ix_entries_name;
                """;
            command.ExecuteNonQuery();
            if(!HasColumn(connection,tx,"catalogue_roots","active_generation"))
            {
                using var alter=connection.CreateCommand(); alter.Transaction=tx;
                alter.CommandText="""
                    ALTER TABLE catalogue_roots ADD COLUMN active_generation INTEGER NOT NULL DEFAULT 1;
                    ALTER TABLE catalogue_roots ADD COLUMN pending_generation INTEGER;
                    """;
                alter.ExecuteNonQuery();
            }
            if(!HasColumn(connection,tx,"catalogue_nodes","generation"))
            {
                using var alter=connection.CreateCommand(); alter.Transaction=tx;
                alter.CommandText="ALTER TABLE catalogue_nodes ADD COLUMN generation INTEGER NOT NULL DEFAULT 1;";
                alter.ExecuteNonQuery();
            }
            if(!HasColumn(connection,tx,"catalogue_nodes","detail"))
            {
                using var alter=connection.CreateCommand(); alter.Transaction=tx;
                alter.CommandText="ALTER TABLE catalogue_nodes ADD COLUMN detail TEXT;";
                alter.ExecuteNonQuery();
            }
            if(!HasColumn(connection,tx,"catalogue_nodes","last_seen_scan"))
            {
                using var alter=connection.CreateCommand(); alter.Transaction=tx;
                alter.CommandText="ALTER TABLE catalogue_nodes ADD COLUMN last_seen_scan INTEGER NOT NULL DEFAULT 0;";
                alter.ExecuteNonQuery();
            }
            var addedNameNorm=false;
            if(!HasColumn(connection,tx,"catalogue_nodes","name_norm"))
            {
                using var alter=connection.CreateCommand(); alter.Transaction=tx;
                alter.CommandText="ALTER TABLE catalogue_nodes ADD COLUMN name_norm TEXT NOT NULL DEFAULT '';";
                alter.ExecuteNonQuery();
                using var populate=connection.CreateCommand(); populate.Transaction=tx;
                populate.CommandText="UPDATE catalogue_nodes SET name_norm=norm_ci(name) WHERE name_norm='';";
                populate.ExecuteNonQuery();
                addedNameNorm=true;
            }
            if(!HasColumn(connection,tx,"catalogue_nodes","extension"))
            {
                using var alter=connection.CreateCommand(); alter.Transaction=tx;
                alter.CommandText="ALTER TABLE catalogue_nodes ADD COLUMN extension TEXT NOT NULL DEFAULT '';";
                alter.ExecuteNonQuery();
                using var populate=connection.CreateCommand(); populate.Transaction=tx;
                populate.CommandText="UPDATE catalogue_nodes SET extension=ext_of(name) WHERE kind=0 AND extension='';";
                populate.ExecuteNonQuery();
            }
            if(current>0 && current<9 && HasColumn(connection,tx,"duplicate_verification","sha256") && !HasColumn(connection,tx,"duplicate_verification","level"))
            {
                using var migrateDuplicates=connection.CreateCommand();migrateDuplicates.Transaction=tx;
                migrateDuplicates.CommandText="""
                    ALTER TABLE duplicate_verification RENAME TO duplicate_verification_v8;
                    CREATE TABLE duplicate_verification(drive_id TEXT NOT NULL,volume_key TEXT NOT NULL,relative_path TEXT NOT NULL,level INTEGER NOT NULL,size INTEGER NOT NULL,modified_at INTEGER NOT NULL,sample_hash TEXT NOT NULL,sha256 TEXT,verified_at TEXT,PRIMARY KEY(drive_id,volume_key,relative_path,level));
                    INSERT INTO duplicate_verification(drive_id,volume_key,relative_path,level,size,modified_at,sample_hash,sha256,verified_at)
                    SELECT drive_id,volume_key,relative_path,2,size,modified_at,sample_hash,sha256,verified_at FROM duplicate_verification_v8 WHERE sha256 IS NOT NULL;
                    DROP TABLE duplicate_verification_v8;
                    """;migrateDuplicates.ExecuteNonQuery();
            }
            using(var indexes=connection.CreateCommand())
            {
                indexes.Transaction=tx;
                indexes.CommandText="""
                    CREATE INDEX IF NOT EXISTS ix_nodes_parent ON catalogue_nodes(root_id,generation,parent_id,name COLLATE NOCASE);
                    CREATE INDEX IF NOT EXISTS ix_nodes_name_norm ON catalogue_nodes(name_norm,root_id,generation);
                    CREATE INDEX IF NOT EXISTS ix_nodes_ext ON catalogue_nodes(root_id,generation,extension) WHERE kind=0;
                    CREATE INDEX IF NOT EXISTS ix_nodes_coverage ON catalogue_nodes(root_id,generation,kind);
                    CREATE INDEX IF NOT EXISTS ix_nodes_status ON catalogue_nodes(root_id,generation,detail);
                    CREATE VIRTUAL TABLE IF NOT EXISTS catalogue_nodes_fts USING fts5(
                        name, content='catalogue_nodes', content_rowid='id', tokenize='trigram');
                    CREATE TABLE IF NOT EXISTS duplicate_verification (
                        drive_id TEXT NOT NULL, volume_key TEXT NOT NULL, relative_path TEXT NOT NULL,
                        level INTEGER NOT NULL DEFAULT 2,size INTEGER NOT NULL, modified_at INTEGER NOT NULL, sample_hash TEXT NOT NULL,
                        sha256 TEXT, verified_at TEXT,
                        PRIMARY KEY(drive_id,volume_key,relative_path,level));
                    CREATE INDEX IF NOT EXISTS ix_duplicate_verification_sha ON duplicate_verification(level,sha256);
                    CREATE INDEX IF NOT EXISTS ix_dup_ver_instant ON duplicate_verification(drive_id,volume_key,size,level DESC,sample_hash);
                    CREATE TABLE IF NOT EXISTS duplicate_hash_cache (
                        volume_serial INTEGER NOT NULL,
                        cache_key TEXT NOT NULL,
                        level INTEGER NOT NULL,
                        size INTEGER NOT NULL,
                        modified_ticks INTEGER NOT NULL,
                        hash TEXT NOT NULL,
                        updated_at TEXT NOT NULL,
                        PRIMARY KEY(volume_serial, cache_key, level)
                    );
                    CREATE TABLE IF NOT EXISTS usn_checkpoints (
                        root_id INTEGER PRIMARY KEY REFERENCES catalogue_roots(id) ON DELETE CASCADE,
                        generation INTEGER NOT NULL, journal_id INTEGER NOT NULL, next_usn INTEGER NOT NULL);
                    CREATE TABLE IF NOT EXISTS scan_policy (id INTEGER PRIMARY KEY CHECK(id=1), signature TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS catalogue_previews (
                        root_id INTEGER PRIMARY KEY REFERENCES catalogue_roots(id) ON DELETE CASCADE);
                    CREATE TABLE IF NOT EXISTS drive_health_baselines (
                        drive_id TEXT PRIMARY KEY REFERENCES drives(id) ON DELETE CASCADE,
                        observed_at TEXT NOT NULL, reading TEXT NOT NULL);
                    """;
                if(current>0 && current<6)
                {
                    using var removeOldIndex=connection.CreateCommand();
                    removeOldIndex.Transaction=tx;
                    removeOldIndex.CommandText="DROP INDEX IF EXISTS ix_nodes_parent;";
                    removeOldIndex.ExecuteNonQuery();
                }
                indexes.ExecuteNonQuery();
            }
            EnsureFtsTriggers(connection,tx);
            if(addedNameNorm || (current>0 && current<10))
            {
                using var rebuildFts=connection.CreateCommand(); rebuildFts.Transaction=tx;
                rebuildFts.CommandText="INSERT INTO catalogue_nodes_fts(catalogue_nodes_fts) VALUES('rebuild');";
                rebuildFts.ExecuteNonQuery();
            }
            DatabaseMigrationRunner.EnsureSchemaVersionTable(connection,tx);
            using(var versionInsert=connection.CreateCommand())
            {
                versionInsert.Transaction=tx;
                versionInsert.CommandText="""
                    INSERT OR REPLACE INTO schema_version (version, description, applied_at)
                    VALUES ($version, $description, $applied_at);
                    """;
                versionInsert.Parameters.AddWithValue("$version",CurrentSchemaVersion);
                versionInsert.Parameters.AddWithValue("$description","Catalogue schema baseline");
                versionInsert.Parameters.AddWithValue("$applied_at",DateTimeOffset.UtcNow.ToString("O"));
                versionInsert.ExecuteNonQuery();
            }
            command.CommandText=$"PRAGMA user_version={CurrentSchemaVersion};";
            command.ExecuteNonQuery();
            tx.Commit();
            return Task.CompletedTask;
        },token);
    }
    private void CreateMigrationBackup(SqliteConnection connection,int currentVersion,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source=new FileInfo(_path);
        if(!source.Exists || source.Length==0) return;
        var root=Path.GetPathRoot(_path);
        if(!string.IsNullOrWhiteSpace(root))
        {
            var available=new DriveInfo(root).AvailableFreeSpace;
            var required=source.Length+64L*1024*1024;
            if(available<required)
                throw new IOException($"Catalogue migration needs about {required/(1024*1024):N0} MiB free for a safe backup.");
        }
        DatabaseMigrationRunner.BackupBeforeMigration(_path,currentVersion,_diagnosticLog);
    }
    private static bool HasColumn(SqliteConnection connection,SqliteTransaction transaction,string table,string column)
    {
        if(table is not ("catalogue_roots" or "catalogue_nodes" or "duplicate_verification"))
            throw new ArgumentException($"Unsupported catalogue table name: {table}",nameof(table));
        using var command=connection.CreateCommand(); command.Transaction=transaction;
        command.CommandText=$"PRAGMA table_info({table});";
        using var reader=command.ExecuteReader();
        while(reader.Read()) if(string.Equals(reader.GetString(1),column,StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
    public Task<IReadOnlyList<SavedDisk>> LoadDisksAsync(CancellationToken token) => Task.Run<IReadOnlyList<SavedDisk>>(() =>
    {
        token.ThrowIfCancellationRequested();
        using var lease=OpenReadOnly(token);
        var connection=lease.Connection;
        using var command=connection.CreateCommand();
        command.CommandText="SELECT id,name,evidence_json,last_seen FROM drives ORDER BY name,id;";
        using var reader=command.ExecuteReader();
        var result=new List<SavedDisk>();
        while(reader.Read())
        {
            token.ThrowIfCancellationRequested();
            result.Add(new(Guid.Parse(reader.GetString(0)),reader.GetString(1),
                JsonSerializer.Deserialize<DiskSnapshot>(reader.GetString(2)) ?? throw new InvalidDataException("Invalid drive record."),
                DateTimeOffset.Parse(reader.GetString(3),System.Globalization.CultureInfo.InvariantCulture)));
        }
        return result;
    },token);

    public Task SaveDiskAsync(SavedDisk disk,CancellationToken token) => WriteAsync(connection =>
    {
        using var tx=connection.BeginTransaction();
        using var command=connection.CreateCommand();
        command.Transaction=tx;
        command.CommandText="""
            INSERT INTO drives(id,name,evidence_json,last_seen) VALUES($id,$name,$evidence,$seen)
            ON CONFLICT(id) DO UPDATE SET name=excluded.name,evidence_json=excluded.evidence_json,last_seen=excluded.last_seen;
            """;
        command.Parameters.AddWithValue("$id",disk.Id.ToString());
        command.Parameters.AddWithValue("$name",disk.Name);
        command.Parameters.AddWithValue("$evidence",JsonSerializer.Serialize(disk.Evidence));
        command.Parameters.AddWithValue("$seen",disk.LastSeen.ToString("O"));
        command.ExecuteNonQuery();
        foreach(var volume in disk.Evidence.Volumes)
        {
            token.ThrowIfCancellationRequested();
            // Do not assign a persistent incarnation from blank identifiers.
            if(string.IsNullOrWhiteSpace(volume.VolumeGuid) || string.IsNullOrWhiteSpace(volume.FileSystemSerial)) continue;
            // Keep former incarnations. A changed filesystem serial gets a new row.
            using var entry=connection.CreateCommand();
            entry.Transaction=tx;
            entry.CommandText="""
                INSERT INTO volumes(id,drive_id,volume_guid,filesystem_serial,mount_point,label,filesystem,capacity,last_seen)
                VALUES(COALESCE((SELECT id FROM volumes WHERE drive_id=$disk AND volume_guid=$guid
                    AND filesystem_serial=$serial LIMIT 1),$id),$disk,$guid,$serial,$mount,$label,$fs,$capacity,$seen)
                ON CONFLICT(id) DO UPDATE SET mount_point=excluded.mount_point,label=excluded.label,
                    filesystem=excluded.filesystem,capacity=excluded.capacity,last_seen=excluded.last_seen;
                """;
            entry.Parameters.AddWithValue("$id",Guid.NewGuid().ToString());
            entry.Parameters.AddWithValue("$disk",disk.Id.ToString());
            entry.Parameters.AddWithValue("$guid",volume.VolumeGuid);
            entry.Parameters.AddWithValue("$serial",volume.FileSystemSerial);
            entry.Parameters.AddWithValue("$mount",volume.MountPoint);
            entry.Parameters.AddWithValue("$label",volume.Label);
            entry.Parameters.AddWithValue("$fs",volume.FileSystem);
            entry.Parameters.AddWithValue("$capacity",volume.Capacity);
            entry.Parameters.AddWithValue("$seen",disk.LastSeen.ToString("O"));
            entry.ExecuteNonQuery();
            using var mount=connection.CreateCommand();
            mount.Transaction=tx;
            mount.CommandText="""
                UPDATE indexed_volumes SET last_mount_point=$mount,label=$label
                WHERE drive_id=$drive AND volume_key=$key
                  AND (last_mount_point<>$mount OR label<>$label);
                """;
            mount.Parameters.AddWithValue("$mount",volume.MountPoint);
            mount.Parameters.AddWithValue("$label",volume.Label);
            mount.Parameters.AddWithValue("$drive",disk.Id.ToString());
            mount.Parameters.AddWithValue("$key",CatalogueVolumeIdentity.From(volume));
            mount.ExecuteNonQuery();
        }
        tx.Commit();
        return Task.CompletedTask;
    },token);

    public Task ReplaceVolumeEntriesAsync(IndexedVolume volume,IAsyncEnumerable<CatalogueEntry> entries,
        CancellationToken token) => ReplaceVolumeEntriesAsync(volume,entries,null,token);

    public Task ReplaceVolumeEntriesAsync(IndexedVolume volume,IAsyncEnumerable<CatalogueEntry> entries,
        UsnCheckpoint? checkpoint,CancellationToken token,bool preview=false) => WriteAsync(async connection =>
    {
        var borrowKb=_budget.WriterBorrowCacheKb;
        _writerBorrowed=true;
        _activeWriterCacheKb=borrowKb;
        _diagnosticLog?.Invoke($"Writer borrowing {borrowKb} KB cache ({_budget.Mode} mode) for indexing {volume.Label}.");
        using(var bulk=connection.CreateCommand())
        {
            bulk.CommandText=$"PRAGMA cache_size=-{borrowKb}; PRAGMA temp_store={_budget.TempStorePragma};";
            bulk.ExecuteNonQuery();
        }
        try
        {
        long rootId,generation,activeGeneration;
        bool resumed;
        // Scan IDs are separate from generation IDs so earlier visits cannot survive reconciliation.
        var scanId=BitConverter.ToInt64(System.Security.Cryptography.RandomNumberGenerator.GetBytes(sizeof(long))) | long.MinValue;
        using(var setup=connection.BeginTransaction())
        {
            using(var header=connection.CreateCommand())
            {
                header.Transaction=setup;
                header.CommandText="""
                    INSERT INTO indexed_volumes(drive_id,volume_key,label,last_mount_point,indexed_at,entry_count)
                    VALUES($drive,$volume,$label,$mount,$indexed,0)
                    ON CONFLICT(drive_id,volume_key) DO UPDATE SET label=excluded.label,last_mount_point=excluded.last_mount_point;
                    """;
                header.Parameters.AddWithValue("$drive",volume.DriveId.ToString()); header.Parameters.AddWithValue("$volume",volume.VolumeKey);
                header.Parameters.AddWithValue("$label",volume.Label); header.Parameters.AddWithValue("$mount",volume.LastMountPoint);
                header.Parameters.AddWithValue("$indexed",volume.IndexedAt.ToString("O")); header.ExecuteNonQuery();
            }
            using(var root=connection.CreateCommand())
            {
                root.Transaction=setup;
                root.CommandText="""
                    INSERT INTO catalogue_roots(drive_id,volume_key,active_generation) VALUES($drive,$volume,0)
                    ON CONFLICT(drive_id,volume_key) DO UPDATE SET volume_key=excluded.volume_key
                    RETURNING id,active_generation,pending_generation;
                    """;
                root.Parameters.AddWithValue("$drive",volume.DriveId.ToString()); root.Parameters.AddWithValue("$volume",volume.VolumeKey);
                using var reader=root.ExecuteReader(); if(!reader.Read()) throw new InvalidDataException("Catalogue root was not created.");
                rootId=reader.GetInt64(0);
                activeGeneration=reader.GetInt64(1);
                resumed=!reader.IsDBNull(2);
                generation=resumed?reader.GetInt64(2):activeGeneration+1;
            }
            using(var prepare=connection.CreateCommand())
            {
                prepare.Transaction=setup;
                prepare.CommandText="""
                    DELETE FROM catalogue_nodes WHERE root_id=$root AND generation<>(SELECT active_generation FROM catalogue_roots WHERE id=$root)
                        AND generation<>$generation;
                    UPDATE catalogue_roots SET pending_generation=$generation WHERE id=$root;
                    """;
                prepare.Parameters.AddWithValue("$root",rootId); prepare.Parameters.AddWithValue("$generation",generation);
                prepare.ExecuteNonQuery();
            }
            setup.Commit();
        }
        long count=0;
        var folderIds=new Dictionary<string,long>(StringComparer.Ordinal);
        using var insert=connection.CreateCommand();
        insert.CommandText="""
            INSERT INTO catalogue_nodes(root_id,parent_id,generation,name,name_norm,extension,kind,size,modified_at,detail,last_seen_scan)
            VALUES($root,$parent,$generation,$name,$nameNorm,$ext,$kind,$size,$modified,$detail,$scan) RETURNING id;
            """;
        var rootParameter=insert.Parameters.Add("$root",SqliteType.Integer);
        var parentParameter=insert.Parameters.Add("$parent",SqliteType.Integer);
        var generationParameter=insert.Parameters.Add("$generation",SqliteType.Integer);
        var nameParameter=insert.Parameters.Add("$name",SqliteType.Text);
        var nameNormParameter=insert.Parameters.Add("$nameNorm",SqliteType.Text);
        var extParameter=insert.Parameters.Add("$ext",SqliteType.Text);
        var kindParameter=insert.Parameters.Add("$kind",SqliteType.Integer);
        var sizeParameter=insert.Parameters.Add("$size",SqliteType.Integer);
        var modifiedParameter=insert.Parameters.Add("$modified",SqliteType.Integer);
        var detailParameter=insert.Parameters.Add("$detail",SqliteType.Text);
        var scanParameter=insert.Parameters.Add("$scan",SqliteType.Integer);
        using var find=connection.CreateCommand();
        find.CommandText="""
            SELECT id FROM catalogue_nodes WHERE root_id=$root AND generation=$generation
              AND parent_id IS $parent AND name=$name COLLATE NOCASE AND name=$name COLLATE BINARY LIMIT 1;
            """;
        var findRoot=find.Parameters.Add("$root",SqliteType.Integer);
        var findGeneration=find.Parameters.Add("$generation",SqliteType.Integer);
        var findParent=find.Parameters.Add("$parent",SqliteType.Integer);
        var findName=find.Parameters.Add("$name",SqliteType.Text);
        using var update=connection.CreateCommand();
        update.CommandText="""
            UPDATE catalogue_nodes SET name_norm=$nameNorm,extension=$ext,kind=$kind,size=$size,modified_at=$modified,detail=$detail,last_seen_scan=$scan WHERE id=$id;
            """;
        var updateId=update.Parameters.Add("$id",SqliteType.Integer);
        var updateNameNorm=update.Parameters.Add("$nameNorm",SqliteType.Text);
        var updateExt=update.Parameters.Add("$ext",SqliteType.Text);
        var updateKind=update.Parameters.Add("$kind",SqliteType.Integer);
        var updateSize=update.Parameters.Add("$size",SqliteType.Integer);
        var updateModified=update.Parameters.Add("$modified",SqliteType.Integer);
        var updateDetail=update.Parameters.Add("$detail",SqliteType.Text);
        var updateScan=update.Parameters.Add("$scan",SqliteType.Integer);
        rootParameter.Value=rootId; generationParameter.Value=generation; scanParameter.Value=scanId;
        findRoot.Value=rootId; findGeneration.Value=generation; updateScan.Value=scanId;
        long failures=0;
        var failedPaths=new HashSet<string>(StringComparer.Ordinal);
        SqliteTransaction? batch=connection.BeginTransaction();
        DropFtsTriggers(connection,batch);
        insert.Transaction=batch; find.Transaction=batch; update.Transaction=batch;
        if(resumed) { find.Prepare(); update.Prepare(); }
        insert.Prepare();
        try
        {
            await foreach(var entry in entries.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if(entry.DriveId!=volume.DriveId || entry.VolumeKey!=volume.VolumeKey)
                    throw new InvalidDataException("Scanner returned an entry for a different volume.");
                object parentValue=entry.ParentPath.Length==0?DBNull.Value:
                    folderIds.TryGetValue(entry.ParentPath,out var parentId)?parentId:
                    throw new InvalidDataException("Scanner returned a child before its parent folder.");
                var norm=entry.Name.ToLowerInvariant();
                var ext=entry.Kind==CatalogueItemKind.File?NormalizeExtension(entry.Name):string.Empty;
                nameParameter.Value=entry.Name; nameNormParameter.Value=norm; extParameter.Value=ext; kindParameter.Value=(int)entry.Kind; sizeParameter.Value=entry.Size;
                modifiedParameter.Value=entry.ModifiedAt.ToUnixTimeSeconds();
                detailParameter.Value=entry.IssueDetail is null?DBNull.Value:entry.IssueDetail;
                if(entry.IssueDetail?.StartsWith("Failed:",StringComparison.Ordinal)==true)
                {
                    failures++;
                    if(activeGeneration>0) failedPaths.Add(entry.RelativePath);
                }
                object? existing=null;
                if(resumed)
                {
                    findParent.Value=parentValue; findName.Value=entry.Name;
                    existing=find.ExecuteScalar();
                }
                long id;
                if(existing is null)
                {
                    parentParameter.Value=parentValue;
                    id=Convert.ToInt64(insert.ExecuteScalar());
                }
                else
                {
                    id=Convert.ToInt64(existing); updateId.Value=id; updateNameNorm.Value=norm; updateExt.Value=ext; updateKind.Value=(int)entry.Kind;
                    updateSize.Value=entry.Size; updateModified.Value=entry.ModifiedAt.ToUnixTimeSeconds();
                    updateDetail.Value=entry.IssueDetail is null?DBNull.Value:entry.IssueDetail;
                    update.ExecuteNonQuery();
                }
                if(entry.Kind==CatalogueItemKind.Folder) folderIds[entry.RelativePath]=id;
                count++;
                if(count%ScanBatchSize==0)
                {
                    batch.Commit(); batch.Dispose(); batch=connection.BeginTransaction();
                    insert.Transaction=batch; find.Transaction=batch; update.Transaction=batch;
                }
            }
            if(failedPaths.Count>0)
            {
                bool rootFailed=failedPaths.Contains(".");
                bool wasPreview=false;
                using(var pv=connection.CreateCommand())
                {
                    pv.Transaction=batch;
                    pv.CommandText="SELECT 1 FROM catalogue_previews WHERE root_id=$root LIMIT 1;";
                    pv.Parameters.AddWithValue("$root",rootId);
                    wasPreview=pv.ExecuteScalar() is not null;
                }
                if(rootFailed)
                    throw new IOException("The scan could not read the volume root. The last complete volume catalogue was kept.");
                if(!wasPreview && count>0 && failedPaths.Count*20L>count &&
                    HasPreviouslyIndexedFailure(connection,batch,rootId,activeGeneration,failedPaths,token))
                    throw new IOException("The scan could not read a significant portion of previously indexed locations. The last complete volume catalogue was kept.");
                if(failedPaths.Count>0)
                    _diagnosticLog?.Invoke($"Published volume with {failedPaths.Count:N0} unreadable/locked path(s) skipped (wasPreview={wasPreview}).");
            }
            using(var publish=connection.CreateCommand())
            {
                publish.Transaction=batch;
                publish.CommandText="""
                    DELETE FROM catalogue_nodes WHERE $resumed AND root_id=$root AND generation=$generation AND last_seen_scan<>$scan;
                    UPDATE catalogue_roots SET active_generation=$generation,pending_generation=NULL WHERE id=$root;
                    UPDATE indexed_volumes SET entry_count=(SELECT COUNT(*) FROM catalogue_nodes WHERE root_id=$root AND generation=$generation),
                        indexed_at=$indexed WHERE drive_id=$drive AND volume_key=$volume;
                    DELETE FROM catalogue_nodes WHERE root_id=$root AND generation<>$generation;
                    DELETE FROM catalogue_entries WHERE drive_id=$drive AND volume_key=$volume;
                    """;
                publish.Parameters.AddWithValue("$generation",generation); publish.Parameters.AddWithValue("$root",rootId);
                publish.Parameters.AddWithValue("$resumed",resumed);
                publish.Parameters.AddWithValue("$scan",scanId);
                publish.Parameters.AddWithValue("$indexed",volume.IndexedAt.ToString("O"));
                publish.Parameters.AddWithValue("$drive",volume.DriveId.ToString()); publish.Parameters.AddWithValue("$volume",volume.VolumeKey);
                publish.ExecuteNonQuery();
            }
            EnsureFtsTriggers(connection,batch);
            using(var rebuildFts=connection.CreateCommand())
            {
                rebuildFts.Transaction=batch;
                rebuildFts.CommandText="INSERT INTO catalogue_nodes_fts(catalogue_nodes_fts) VALUES('rebuild');";
                rebuildFts.ExecuteNonQuery();
            }
            WriteUsnCheckpoint(connection,batch,rootId,generation,failures==0?checkpoint:null);
            using(var mark=connection.CreateCommand())
            {
                mark.Transaction=batch;
                mark.CommandText=preview?"INSERT OR IGNORE INTO catalogue_previews(root_id) VALUES($root);":
                    "DELETE FROM catalogue_previews WHERE root_id=$root;";
                mark.Parameters.AddWithValue("$root",rootId);
                mark.ExecuteNonQuery();
            }
            token.ThrowIfCancellationRequested();
            batch.Commit(); batch.Dispose(); batch=null;
        }
        finally { batch?.Dispose(); }
        }
        finally
        {
            _writerBorrowed=false;
            ApplyWriterBaselinePragmas(connection,force:true);
            RunShrinkPragma(connection);
            _diagnosticLog?.Invoke($"Writer restored {_budget.PerConnectionCacheKb} KB baseline cache and ran PRAGMA shrink_memory.");
        }
    },token);

    public Task<IReadOnlyList<IndexedVolume>> LoadIndexedVolumesAsync(CancellationToken token) =>
        Task.Run<IReadOnlyList<IndexedVolume>>(() =>
        {
            token.ThrowIfCancellationRequested();
            using var lease=OpenReadOnly(token);
            var connection=lease.Connection;
            using var command=connection.CreateCommand();
            command.CommandText="""
                SELECT v.drive_id,v.volume_key,v.label,v.last_mount_point,v.indexed_at,v.entry_count,
                    (SELECT COUNT(*) FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                     WHERE r.drive_id=v.drive_id AND r.volume_key=v.volume_key AND n.generation=r.active_generation AND n.kind=0),
                    (SELECT COUNT(*) FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                     WHERE r.drive_id=v.drive_id AND r.volume_key=v.volume_key AND n.generation=r.active_generation AND n.kind=1),
                    (SELECT COUNT(*) FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                     WHERE r.drive_id=v.drive_id AND r.volume_key=v.volume_key AND n.generation=r.active_generation
                       AND (n.detail LIKE 'Excluded:%' OR n.detail LIKE 'Cloud only:%')),
                    (SELECT COUNT(*) FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                     WHERE r.drive_id=v.drive_id AND r.volume_key=v.volume_key AND n.generation=r.active_generation AND n.detail LIKE 'Failed:%'),
                    (SELECT COUNT(*) FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                     WHERE r.drive_id=v.drive_id AND r.volume_key=v.volume_key AND r.pending_generation IS NOT NULL AND n.generation=r.pending_generation),
                    EXISTS(SELECT 1 FROM catalogue_previews p JOIN catalogue_roots r ON r.id=p.root_id
                      WHERE r.drive_id=v.drive_id AND r.volume_key=v.volume_key)
                FROM indexed_volumes v ORDER BY v.label,v.drive_id,v.volume_key;
                """;
            using var reader=command.ExecuteReader();
            var result=new List<IndexedVolume>();
            while(reader.Read()) result.Add(new(Guid.Parse(reader.GetString(0)),reader.GetString(1),reader.GetString(2),
                reader.GetString(3),ParseDate(reader.GetString(4)),reader.GetInt64(5),reader.GetInt64(6),
                reader.GetInt64(7),reader.GetInt64(8),reader.GetInt64(9),reader.GetInt64(10),reader.GetBoolean(11)));
            return result;
        },token);

    private sealed record SearchCursor(string Name,int SourceRank,long SortId,int MatchRank,int Offset=0);
    public async Task<IReadOnlyList<CatalogueResult>> SearchAsync(CatalogueQuery query,CancellationToken token) =>
        (await SearchPageAsync(query,null,token)).Items;

    public async Task<CataloguePage> SearchPageAsync(CatalogueQuery query,string? cursor,CancellationToken token)
    {
        query=query with { Text=query.Text?.Replace('\\','/')??string.Empty };
        var limit=Math.Clamp(query.Limit,1,2000);
        SearchCursor? after=null;
        if(!string.IsNullOrWhiteSpace(cursor))
        {
            try { after=JsonSerializer.Deserialize<SearchCursor>(Convert.FromBase64String(cursor)); }
            catch(Exception error) when(error is FormatException or JsonException)
                { throw new ArgumentException("Search continuation token is invalid.",nameof(cursor)); }
        }
        var useOffset=query.SortOrder!=CatalogueSortOrder.Relevance;
        var offset=useOffset?(after?.Offset??0):0;
        var compact=ReadCompactSearchAsync(query with {Limit=limit+1},after,token,offset);
        var unicode=UsesUnicodeSearch(query.Text);
        var shortQuery=(query.Text?.Length??0)<3;
        var legacyOrder=query.SortOrder switch
        {
            CatalogueSortOrder.SizeDesc=>"e.size DESC,e.name COLLATE NOCASE,e.rowid",
            CatalogueSortOrder.ModifiedDesc=>"e.modified_at DESC,e.name COLLATE NOCASE,e.rowid",
            CatalogueSortOrder.NameAsc=>"e.name COLLATE NOCASE,e.rowid",
            _=>unicode
                ? "CASE WHEN $text<>'' AND equals_ci(e.name,$text) THEN 0 ELSE 1 END,e.name COLLATE NOCASE,e.rowid"
                : "CASE WHEN $text<>'' AND e.name COLLATE NOCASE=$text THEN 0 ELSE 1 END,e.name COLLATE NOCASE,e.rowid"
        };
        var legacyTextPredicate=string.IsNullOrEmpty(query.Text)
            ? "1=1"
            : unicode
                ? "(contains_ci(e.name,$text) OR ($matchFolder=1 AND length($text)>=3 AND contains_ci(e.relative_path,$text)))"
                : shortQuery
                    ? "instr(lower(e.name),lower($text))=1"
                    : "(instr(lower(e.name),lower($text))>0 OR ($matchFolder=1 AND instr(lower(e.relative_path),lower($text))>0))";
        var legacyAfterRankExpr=unicode
            ? "CASE WHEN $text<>'' AND equals_ci(e.name,$text) THEN 0 ELSE 1 END"
            : "CASE WHEN $text<>'' AND e.name COLLATE NOCASE=$text THEN 0 ELSE 1 END";
        var legacy=ReadEntriesAsync($"""
            WHERE ($drive IS NULL OR e.drive_id=$drive)
              AND ($kind IS NULL OR e.kind=$kind)
              AND {legacyTextPredicate}
              AND (($minimumSize IS NULL AND $maximumSize IS NULL) OR
                   (e.kind=0 AND ($minimumSize IS NULL OR e.size >= $minimumSize)
                              AND ($maximumSize IS NULL OR e.size <= $maximumSize)))
              AND ($hasExtensions=0 OR (e.kind=0 AND EXISTS(SELECT 1 FROM json_each($extensions) WHERE lower(e.name) LIKE '%.'||value)))
              AND ($modifiedAfterIso IS NULL OR e.modified_at >= $modifiedAfterIso)
              AND ($excludeSystem=0 OR NOT is_system_entry(e.name,e.relative_path,e.kind))
              AND ($onlineOnly IS NULL OR
                   ($onlineOnly=1 AND EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=e.drive_id)) OR
                   ($onlineOnly=0 AND NOT EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=e.drive_id)))
              AND ($useOffset=1 OR $afterName IS NULL OR
                ({legacyAfterRankExpr}, e.name COLLATE NOCASE, 1, e.rowid)
                    > ($afterMatchRank,$afterName COLLATE NOCASE,$afterRank,$afterId))
            ORDER BY {legacyOrder} LIMIT $limit OFFSET $offset;
            """,query.DriveId,query.Kind,query.Text??string.Empty,null,null,limit+1,token,
                useOffset?null:after?.Name,useOffset?null:after?.SourceRank,useOffset?null:after?.SortId,query.MinimumSize,query.MaximumSize,
                query.OnlineOnly,query.OnlineDriveIds,useOffset?null:after?.MatchRank,query.Extensions,query.ModifiedAfterUnix,useOffset?offset:0,useOffset,query.ExcludeSystemFiles,query.MatchInFolderNames);
        try { await Task.WhenAll(compact,legacy); }
        catch(SqliteException error) when(error.SqliteErrorCode==9 && token.IsCancellationRequested)
        { throw new OperationCanceledException("Catalogue search was cancelled.",error,token); }
        token.ThrowIfCancellationRequested();
        int MatchRank(CatalogueResult item) => !string.IsNullOrEmpty(query.Text) &&
            (unicode?string.Equals(item.Entry.Name,query.Text,StringComparison.OrdinalIgnoreCase):
                SqliteNoCaseComparer.Instance.Compare(item.Entry.Name,query.Text)==0) ? 0 : 1;
        IEnumerable<CatalogueResult> ordered=query.SortOrder switch
        {
            CatalogueSortOrder.SizeDesc=>compact.Result.Concat(legacy.Result)
                .OrderByDescending(x=>x.Entry.Size).ThenBy(x=>x.Entry.Name,SqliteNoCaseComparer.Instance).ThenBy(x=>x.SourceRank).ThenBy(x=>x.SortId),
            CatalogueSortOrder.ModifiedDesc=>compact.Result.Concat(legacy.Result)
                .OrderByDescending(x=>x.Entry.ModifiedAt).ThenBy(x=>x.Entry.Name,SqliteNoCaseComparer.Instance).ThenBy(x=>x.SourceRank).ThenBy(x=>x.SortId),
            CatalogueSortOrder.NameAsc=>compact.Result.Concat(legacy.Result)
                .OrderBy(x=>x.Entry.Name,SqliteNoCaseComparer.Instance).ThenBy(x=>x.SourceRank).ThenBy(x=>x.SortId),
            _=>compact.Result.Concat(legacy.Result)
                .OrderBy(MatchRank).ThenBy(x=>x.Entry.Name,SqliteNoCaseComparer.Instance).ThenBy(x=>x.SourceRank).ThenBy(x=>x.SortId)
        };
        var combined=ordered.Take(limit+1).ToArray();
        var hasMore=combined.Length>limit;
        var items=combined.Take(limit).ToArray();
        var next=hasMore && items.Length>0?Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
            new SearchCursor(items[^1].Entry.Name,items[^1].SourceRank,items[^1].SortId,MatchRank(items[^1]),useOffset?offset+items.Length:0))):null;
        return new(items,next);
    }

    public async Task<IReadOnlyList<CatalogueResult>> BrowseAsync(Guid driveId,string volumeKey,string parentPath,
        CancellationToken token)
    {
        var compact=await ReadCompactBrowseAsync(driveId,volumeKey,parentPath,token);
        if(compact is not null) return compact;
        return await ReadEntriesAsync("""
            WHERE e.drive_id=$drive AND e.volume_key=$volume AND e.parent_path=$parent
            ORDER BY e.kind DESC,e.name COLLATE NOCASE LIMIT $limit;
            """,driveId,null,string.Empty,volumeKey,parentPath,2000,token);
    }

    private Task<IReadOnlyList<CatalogueResult>> ReadCompactSearchAsync(CatalogueQuery query,SearchCursor? after,CancellationToken token,int offset=0) =>
        Task.Run<IReadOnlyList<CatalogueResult>>(() =>
        {
            token.ThrowIfCancellationRequested();
            using var lease=OpenReadOnly(token,interactive:query.Interactive);
            var connection=lease.Connection;
            var useOffset=query.SortOrder!=CatalogueSortOrder.Relevance;
            var orderClause=query.SortOrder switch
            {
                CatalogueSortOrder.SizeDesc=>"n.size DESC,n.name COLLATE NOCASE,n.id",
                CatalogueSortOrder.ModifiedDesc=>"n.modified_at DESC,n.name COLLATE NOCASE,n.id",
                CatalogueSortOrder.NameAsc=>"n.name COLLATE NOCASE,n.id",
                _=>"match_rank,n.name COLLATE NOCASE,n.id"
            };
            var outerOrder=query.SortOrder switch
            {
                CatalogueSortOrder.SizeDesc=>"m.size DESC,m.name COLLATE NOCASE,m.id",
                CatalogueSortOrder.ModifiedDesc=>"m.modified_at DESC,m.name COLLATE NOCASE,m.id",
                CatalogueSortOrder.NameAsc=>"m.name COLLATE NOCASE,m.id",
                _=>"m.match_rank,m.name COLLATE NOCASE,m.id"
            };
            var rawText=query.Text??string.Empty;
            var exts=(query.Extensions??Array.Empty<string>()).Select(x=>x.TrimStart('.').ToLowerInvariant()).Where(x=>x.Length>0).Distinct(StringComparer.Ordinal).ToArray();
            var extFilterSql=exts.Length==0
                ? "1=1"
                : $"(n.kind=0 AND n.extension IN ({string.Join(',',Enumerable.Range(0,exts.Length).Select(i=>$"$ext{i}"))}))";
            var onlineDrivesJson=JsonSerializer.Serialize((query.OnlineDriveIds??new HashSet<Guid>()).Select(x=>x.ToString()));

            var hasSlash=rawText.Contains('/');
            string[] folderSegments=Array.Empty<string>();
            string fileTerm=rawText;
            if(hasSlash)
            {
                var parts=rawText.Split('/');
                folderSegments=parts[..^1].Where(s=>s.Length>0).ToArray();
                fileTerm=parts[^1];
            }

            var scopedMode=folderSegments.Length>0;
            if(scopedMode)
            {
                var seg0Norm=folderSegments[0].ToLowerInvariant();
                var (seg0Lo,seg0Hi)=PrefixBounds(seg0Norm);
                var seg0Fts=ToFtsTrigramMatch(folderSegments[0]);
                var segNormJson=JsonSerializer.Serialize(folderSegments.Select(s=>s.ToLowerInvariant()).ToArray());
                using var setupCmd=connection.CreateCommand();
                var seg0FtsSql=seg0Fts is null
                    ? "SELECT id FROM catalogue_nodes WHERE name_norm>=$seg0Lo AND name_norm<$seg0Hi"
                    : "SELECT id FROM catalogue_nodes WHERE name_norm>=$seg0Lo AND name_norm<$seg0Hi UNION SELECT rowid FROM catalogue_nodes_fts WHERE catalogue_nodes_fts MATCH $seg0Fts";
                setupCmd.CommandText=$$"""
                    CREATE TEMP TABLE IF NOT EXISTS _search_scope(id INTEGER PRIMARY KEY);
                    DELETE FROM _search_scope;
                    WITH RECURSIVE seed_seg0(id,root_id,generation) AS (
                        SELECT n.id,n.root_id,n.generation
                        FROM ({{seg0FtsSql}}) s
                        JOIN catalogue_nodes n ON n.id=s.id
                        JOIN catalogue_roots r ON r.id=n.root_id
                        WHERE n.generation=r.active_generation AND n.kind=1
                          AND ($drive IS NULL OR r.drive_id=$drive)
                          AND ($onlineOnly IS NULL OR
                               ($onlineOnly=1 AND EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)) OR
                               ($onlineOnly=0 AND NOT EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)))
                    ),
                    chain(id,root_id,generation,step) AS (
                        SELECT id,root_id,generation,1 FROM seed_seg0
                        UNION ALL
                        SELECT c.id,c.root_id,c.generation,chain.step+1
                        FROM chain CROSS JOIN catalogue_nodes c
                        WHERE chain.step<$segCount
                          AND c.root_id=chain.root_id AND c.generation=chain.generation
                          AND c.parent_id=chain.id AND c.kind=1
                          AND instr(c.name_norm,json_extract($segNormJson,'$['||chain.step||']'))>0
                    ),
                    matched_folders(id,root_id,generation) AS (
                        SELECT id,root_id,generation FROM chain WHERE step=$segCount
                    ),
                    subtree_folders(id,root_id,generation) AS (
                        SELECT id,root_id,generation FROM matched_folders
                        UNION ALL
                        SELECT c.id,c.root_id,c.generation
                        FROM subtree_folders s CROSS JOIN catalogue_nodes c
                        WHERE c.root_id=s.root_id AND c.generation=s.generation AND c.parent_id=s.id AND c.kind=1
                    )
                    INSERT OR IGNORE INTO temp._search_scope(id)
                    SELECT c.id FROM subtree_folders sf CROSS JOIN catalogue_nodes c
                    WHERE c.root_id=sf.root_id AND c.generation=sf.generation AND c.parent_id=sf.id;
                    """;
                setupCmd.Parameters.AddWithValue("$seg0Lo",seg0Lo);
                setupCmd.Parameters.AddWithValue("$seg0Hi",seg0Hi);
                setupCmd.Parameters.AddWithValue("$seg0Fts",seg0Fts??"\"\"\"");
                setupCmd.Parameters.AddWithValue("$segCount",folderSegments.Length);
                setupCmd.Parameters.AddWithValue("$segNormJson",segNormJson);
                setupCmd.Parameters.AddWithValue("$drive",query.DriveId is null?DBNull.Value:query.DriveId.Value.ToString());
                setupCmd.Parameters.AddWithValue("$onlineOnly",query.OnlineOnly is null?DBNull.Value:query.OnlineOnly.Value?1:0);
                setupCmd.Parameters.AddWithValue("$onlineDrives",onlineDrivesJson);
                setupCmd.ExecuteNonQuery();
            }

            try
            {
                var termNorm=fileTerm.ToLowerInvariant();
                var (lo,hi)=PrefixBounds(termNorm);
                var fts=ToFtsTrigramMatch(fileTerm);

                string matchesCte;
                if(scopedMode && fileTerm.Length==0)
                {
                    matchesCte=$$"""
                        WITH matches AS (
                            SELECT n.id,n.parent_id,n.name,n.kind,n.size,n.modified_at,r.drive_id,r.volume_key,n.detail,
                                1 AS match_rank
                            FROM temp._search_scope sc
                            JOIN catalogue_nodes n ON n.id=sc.id
                            JOIN catalogue_roots r ON r.id=n.root_id
                            WHERE n.generation=r.active_generation
                              AND ($drive IS NULL OR r.drive_id=$drive) AND ($kind IS NULL OR n.kind=$kind)
                              AND (($minimumSize IS NULL AND $maximumSize IS NULL) OR
                                   (n.kind=0 AND ($minimumSize IS NULL OR n.size >= $minimumSize)
                                              AND ($maximumSize IS NULL OR n.size <= $maximumSize)))
                              AND {{extFilterSql}}
                              AND ($modifiedAfter IS NULL OR n.modified_at >= $modifiedAfter)
                              AND ($excludeSystem=0 OR n.kind<>0 OR NOT is_system_ext(n.name))
                              AND ($useOffset=1 OR $afterName IS NULL OR
                                (1,n.name COLLATE NOCASE,0,n.id) > ($afterMatchRank,$afterName COLLATE NOCASE,$afterRank,$afterId))
                            ORDER BY {{orderClause}} LIMIT $limit OFFSET $offset
                        )
                        """;
                }
                else if(scopedMode && fileTerm.Length<3)
                {
                    matchesCte=$$"""
                        WITH matches AS (
                            SELECT n.id,n.parent_id,n.name,n.kind,n.size,n.modified_at,r.drive_id,r.volume_key,n.detail,
                                CASE WHEN n.name_norm=$fileTermNorm THEN 0 ELSE 1 END AS match_rank
                            FROM temp._search_scope sc
                            JOIN catalogue_nodes n ON n.id=sc.id
                            JOIN catalogue_roots r ON r.id=n.root_id
                            WHERE n.generation=r.active_generation
                              AND n.name_norm>=$lo AND n.name_norm<$hi
                              AND ($drive IS NULL OR r.drive_id=$drive) AND ($kind IS NULL OR n.kind=$kind)
                              AND (($minimumSize IS NULL AND $maximumSize IS NULL) OR
                                   (n.kind=0 AND ($minimumSize IS NULL OR n.size >= $minimumSize)
                                              AND ($maximumSize IS NULL OR n.size <= $maximumSize)))
                              AND {{extFilterSql}}
                              AND ($modifiedAfter IS NULL OR n.modified_at >= $modifiedAfter)
                              AND ($excludeSystem=0 OR n.kind<>0 OR NOT is_system_ext(n.name))
                              AND ($useOffset=1 OR $afterName IS NULL OR
                                (match_rank,n.name COLLATE NOCASE,0,n.id) > ($afterMatchRank,$afterName COLLATE NOCASE,$afterRank,$afterId))
                            ORDER BY {{orderClause}} LIMIT $limit OFFSET $offset
                        )
                        """;
                }
                else if(scopedMode)
                {
                    matchesCte=$$"""
                        WITH fts_hits(id) AS MATERIALIZED (
                            SELECT rowid FROM catalogue_nodes_fts WHERE catalogue_nodes_fts MATCH $fts
                        ),
                        scoped_candidates(id) AS (
                            SELECT sc.id FROM temp._search_scope sc JOIN catalogue_nodes n ON n.id=sc.id WHERE n.name_norm>=$lo AND n.name_norm<$hi
                            UNION
                            SELECT sc.id FROM temp._search_scope sc JOIN fts_hits f ON f.id=sc.id
                        ),
                        matches AS (
                            SELECT n.id,n.parent_id,n.name,n.kind,n.size,n.modified_at,r.drive_id,r.volume_key,n.detail,
                                CASE WHEN n.name_norm=$fileTermNorm THEN 0 ELSE 1 END AS match_rank
                            FROM scoped_candidates sc
                            JOIN catalogue_nodes n ON n.id=sc.id
                            JOIN catalogue_roots r ON r.id=n.root_id
                            WHERE n.generation=r.active_generation
                              AND ($drive IS NULL OR r.drive_id=$drive) AND ($kind IS NULL OR n.kind=$kind)
                              AND (($minimumSize IS NULL AND $maximumSize IS NULL) OR
                                   (n.kind=0 AND ($minimumSize IS NULL OR n.size >= $minimumSize)
                                              AND ($maximumSize IS NULL OR n.size <= $maximumSize)))
                              AND {{extFilterSql}}
                              AND ($modifiedAfter IS NULL OR n.modified_at >= $modifiedAfter)
                              AND ($excludeSystem=0 OR n.kind<>0 OR NOT is_system_ext(n.name))
                              AND ($useOffset=1 OR $afterName IS NULL OR
                                (match_rank,n.name COLLATE NOCASE,0,n.id) > ($afterMatchRank,$afterName COLLATE NOCASE,$afterRank,$afterId))
                            ORDER BY {{orderClause}} LIMIT $limit OFFSET $offset
                        )
                        """;
                }
                else if(fileTerm.Length==0)
                {
                    matchesCte=$$"""
                        WITH matches AS (
                            SELECT n.id,n.parent_id,n.name,n.kind,n.size,n.modified_at,r.drive_id,r.volume_key,n.detail,
                                1 AS match_rank
                            FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                            WHERE n.generation=r.active_generation
                              AND ($drive IS NULL OR r.drive_id=$drive) AND ($kind IS NULL OR n.kind=$kind)
                              AND (($minimumSize IS NULL AND $maximumSize IS NULL) OR
                                   (n.kind=0 AND ($minimumSize IS NULL OR n.size >= $minimumSize)
                                              AND ($maximumSize IS NULL OR n.size <= $maximumSize)))
                              AND {{extFilterSql}}
                              AND ($modifiedAfter IS NULL OR n.modified_at >= $modifiedAfter)
                              AND ($excludeSystem=0 OR n.kind<>0 OR NOT is_system_ext(n.name))
                              AND ($onlineOnly IS NULL OR
                                   ($onlineOnly=1 AND EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)) OR
                                   ($onlineOnly=0 AND NOT EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)))
                              AND ($useOffset=1 OR $afterName IS NULL OR
                                (1,n.name COLLATE NOCASE,0,n.id) > ($afterMatchRank,$afterName COLLATE NOCASE,$afterRank,$afterId))
                            ORDER BY {{orderClause}} LIMIT $limit OFFSET $offset
                        )
                        """;
                }
                else if(fileTerm.Length<3)
                {
                    // Short queries (< 3 chars): strict prefix-only B-tree range scan via ix_nodes_name_norm (no folder expansion, no full scan).
                    matchesCte=$$"""
                        WITH matches AS (
                            SELECT n.id,n.parent_id,n.name,n.kind,n.size,n.modified_at,r.drive_id,r.volume_key,n.detail,
                                CASE WHEN n.name_norm=$fileTermNorm THEN 0 ELSE 1 END AS match_rank
                            FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                            WHERE n.name_norm>=$lo AND n.name_norm<$hi
                              AND n.generation=r.active_generation
                              AND ($drive IS NULL OR r.drive_id=$drive) AND ($kind IS NULL OR n.kind=$kind)
                              AND (($minimumSize IS NULL AND $maximumSize IS NULL) OR
                                   (n.kind=0 AND ($minimumSize IS NULL OR n.size >= $minimumSize)
                                              AND ($maximumSize IS NULL OR n.size <= $maximumSize)))
                              AND {{extFilterSql}}
                              AND ($modifiedAfter IS NULL OR n.modified_at >= $modifiedAfter)
                              AND ($excludeSystem=0 OR n.kind<>0 OR NOT is_system_ext(n.name))
                              AND ($onlineOnly IS NULL OR
                                   ($onlineOnly=1 AND EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)) OR
                                   ($onlineOnly=0 AND NOT EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)))
                              AND ($useOffset=1 OR $afterName IS NULL OR
                                (match_rank,n.name COLLATE NOCASE,0,n.id) > ($afterMatchRank,$afterName COLLATE NOCASE,$afterRank,$afterId))
                            ORDER BY {{orderClause}} LIMIT $limit OFFSET $offset
                        )
                        """;
                }
                else if(!query.MatchInFolderNames)
                {
                    // Name-only fast path (default): B-tree prefix + FTS5 trigram match on name, zero folder subtree expansion.
                    matchesCte=$$"""
                        WITH candidate_ids(id) AS (
                            SELECT id FROM catalogue_nodes WHERE name_norm>=$lo AND name_norm<$hi
                            UNION
                            SELECT rowid FROM catalogue_nodes_fts WHERE catalogue_nodes_fts MATCH $fts
                        ),
                        matches AS (
                            SELECT n.id,n.parent_id,n.name,n.kind,n.size,n.modified_at,r.drive_id,r.volume_key,n.detail,
                                CASE WHEN n.name_norm=$fileTermNorm THEN 0 ELSE 1 END AS match_rank
                            FROM candidate_ids c
                            JOIN catalogue_nodes n ON n.id=c.id
                            JOIN catalogue_roots r ON r.id=n.root_id
                            WHERE n.generation=r.active_generation
                              AND ($drive IS NULL OR r.drive_id=$drive) AND ($kind IS NULL OR n.kind=$kind)
                              AND (($minimumSize IS NULL AND $maximumSize IS NULL) OR
                                   (n.kind=0 AND ($minimumSize IS NULL OR n.size >= $minimumSize)
                                              AND ($maximumSize IS NULL OR n.size <= $maximumSize)))
                              AND {{extFilterSql}}
                              AND ($modifiedAfter IS NULL OR n.modified_at >= $modifiedAfter)
                              AND ($excludeSystem=0 OR n.kind<>0 OR NOT is_system_ext(n.name))
                              AND ($onlineOnly IS NULL OR
                                   ($onlineOnly=1 AND EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)) OR
                                   ($onlineOnly=0 AND NOT EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)))
                              AND ($useOffset=1 OR $afterName IS NULL OR
                                (match_rank,n.name COLLATE NOCASE,0,n.id) > ($afterMatchRank,$afterName COLLATE NOCASE,$afterRank,$afterId))
                            ORDER BY {{orderClause}} LIMIT $limit OFFSET $offset
                        )
                        """;
                }
                else
                {
                    // Opt-in folder-name matching (capped at 50 seed folders and 5,000 path matches).
                    matchesCte=$$"""
                        WITH RECURSIVE seed_folders(id,root_id,generation) AS (
                            SELECT n.id,n.root_id,n.generation
                            FROM (
                                SELECT id FROM catalogue_nodes WHERE name_norm>=$lo AND name_norm<$hi
                                UNION
                                SELECT rowid FROM catalogue_nodes_fts WHERE catalogue_nodes_fts MATCH $fts
                            ) s
                            JOIN catalogue_nodes n ON n.id=s.id
                            JOIN catalogue_roots r ON r.id=n.root_id
                            WHERE n.generation=r.active_generation AND n.kind=1
                              AND ($drive IS NULL OR r.drive_id=$drive)
                              AND ($onlineOnly IS NULL OR
                                   ($onlineOnly=1 AND EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)) OR
                                   ($onlineOnly=0 AND NOT EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)))
                            LIMIT 50
                        ),
                        path_matches(id,root_id,generation) AS (
                            SELECT id,root_id,generation FROM seed_folders
                            UNION
                            SELECT child.id,child.root_id,child.generation
                            FROM path_matches parent CROSS JOIN catalogue_nodes child
                            WHERE child.root_id=parent.root_id AND child.generation=parent.generation AND child.parent_id=parent.id
                            LIMIT 5000
                        ),
                        candidate_ids(id) AS (
                            SELECT id FROM catalogue_nodes WHERE name_norm>=$lo AND name_norm<$hi
                            UNION
                            SELECT rowid FROM catalogue_nodes_fts WHERE catalogue_nodes_fts MATCH $fts
                            UNION
                            SELECT id FROM path_matches
                        ),
                        matches AS (
                            SELECT n.id,n.parent_id,n.name,n.kind,n.size,n.modified_at,r.drive_id,r.volume_key,n.detail,
                                CASE WHEN n.name_norm=$fileTermNorm THEN 0 ELSE 1 END AS match_rank
                            FROM candidate_ids c
                            JOIN catalogue_nodes n ON n.id=c.id
                            JOIN catalogue_roots r ON r.id=n.root_id
                            WHERE n.generation=r.active_generation
                              AND ($drive IS NULL OR r.drive_id=$drive) AND ($kind IS NULL OR n.kind=$kind)
                              AND (($minimumSize IS NULL AND $maximumSize IS NULL) OR
                                   (n.kind=0 AND ($minimumSize IS NULL OR n.size >= $minimumSize)
                                              AND ($maximumSize IS NULL OR n.size <= $maximumSize)))
                              AND {{extFilterSql}}
                              AND ($modifiedAfter IS NULL OR n.modified_at >= $modifiedAfter)
                              AND ($excludeSystem=0 OR n.kind<>0 OR NOT is_system_ext(n.name))
                              AND ($onlineOnly IS NULL OR
                                   ($onlineOnly=1 AND EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)) OR
                                   ($onlineOnly=0 AND NOT EXISTS(SELECT 1 FROM json_each($onlineDrives) WHERE value=r.drive_id)))
                              AND ($useOffset=1 OR $afterName IS NULL OR
                                (match_rank,n.name COLLATE NOCASE,0,n.id) > ($afterMatchRank,$afterName COLLATE NOCASE,$afterRank,$afterId))
                            ORDER BY {{orderClause}} LIMIT $limit OFFSET $offset
                        )
                        """;
                }

                using var command=connection.CreateCommand();
                command.CommandText=$$"""
                    {{matchesCte}}
                    SELECT m.drive_id,m.volume_key,m.parent_id,
                           m.name,m.kind,m.size,m.modified_at,d.name,v.label,v.last_mount_point,v.indexed_at,m.detail,m.id
                    FROM matches m JOIN drives d ON d.id=m.drive_id
                    JOIN indexed_volumes v ON v.drive_id=m.drive_id AND v.volume_key=m.volume_key
                    ORDER BY {{outerOrder}};
                    """;
                command.Parameters.AddWithValue("$excludeSystem",query.ExcludeSystemFiles?1:0);
                command.Parameters.AddWithValue("$drive",query.DriveId is null?DBNull.Value:query.DriveId.Value.ToString());
                command.Parameters.AddWithValue("$kind",query.Kind is null?DBNull.Value:(int)query.Kind.Value);
                command.Parameters.AddWithValue("$fileTermNorm",termNorm);
                command.Parameters.AddWithValue("$lo",lo);
                command.Parameters.AddWithValue("$hi",hi);
                command.Parameters.AddWithValue("$fts",fts??"\"\"\"");
                command.Parameters.AddWithValue("$minimumSize",query.MinimumSize is null?DBNull.Value:query.MinimumSize.Value);
                command.Parameters.AddWithValue("$maximumSize",query.MaximumSize is null?DBNull.Value:query.MaximumSize.Value);
                for(var i=0;i<exts.Length;i++)
                    command.Parameters.AddWithValue($"$ext{i}",exts[i]);
                command.Parameters.AddWithValue("$modifiedAfter",query.ModifiedAfterUnix is null?DBNull.Value:query.ModifiedAfterUnix.Value);
                command.Parameters.AddWithValue("$useOffset",useOffset?1:0);
                command.Parameters.AddWithValue("$offset",useOffset?offset:0);
                command.Parameters.AddWithValue("$onlineOnly",query.OnlineOnly is null?DBNull.Value:query.OnlineOnly.Value?1:0);
                command.Parameters.AddWithValue("$onlineDrives",onlineDrivesJson);
                command.Parameters.AddWithValue("$limit",query.Limit);
                command.Parameters.AddWithValue("$afterName",useOffset||after is null?DBNull.Value:after.Name);
                command.Parameters.AddWithValue("$afterRank",useOffset||after is null?DBNull.Value:(object)after.SourceRank);
                command.Parameters.AddWithValue("$afterMatchRank",useOffset||after is null?DBNull.Value:(object)after.MatchRank);
                command.Parameters.AddWithValue("$afterId",useOffset||after is null?DBNull.Value:(object)after.SortId);
                var rawRows=new List<(string DriveId,string VolumeKey,long? ParentId,string Name,CatalogueItemKind Kind,long Size,long ModifiedAt,string DriveName,string VolumeLabel,string MountPoint,string IndexedAt,string? Detail,long Id)>();
                using(var reader=command.ExecuteReader())
                {
                    while(reader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        rawRows.Add((
                            reader.GetString(0),
                            reader.GetString(1),
                            reader.IsDBNull(2)?null:reader.GetInt64(2),
                            reader.GetString(3),
                            (CatalogueItemKind)reader.GetInt32(4),
                            reader.GetInt64(5),
                            reader.GetInt64(6),
                            reader.GetString(7),
                            reader.GetString(8),
                            reader.GetString(9),
                            reader.GetString(10),
                            reader.IsDBNull(11)?null:reader.GetString(11),
                            reader.GetInt64(12)));
                    }
                }
                var parentCache=ResolveParentPaths(connection,rawRows.Select(r=>r.ParentId),token);
                var result=new List<CatalogueResult>(rawRows.Count);
                foreach(var row in rawRows)
                {
                    token.ThrowIfCancellationRequested();
                    var parentPath=row.ParentId is { } pid && parentCache.TryGetValue(pid,out var resolved)?resolved:string.Empty;
                    var relative=parentPath.Length==0?row.Name:parentPath+"/"+row.Name;
                    if(query.ExcludeSystemFiles && SystemFileFilter.IsExcludedEntry(row.Name,relative,row.Kind)) continue;
                    var entry=new CatalogueEntry(Guid.Parse(row.DriveId),row.VolumeKey,relative,
                        parentPath,row.Name,Path.GetExtension(row.Name),row.Kind,
                        row.Size,DateTimeOffset.FromUnixTimeSeconds(row.ModifiedAt),row.Detail);
                    result.Add(new(entry,row.DriveName,row.VolumeLabel,row.MountPoint,ParseDate(row.IndexedAt),row.Id,0));
                }
                return result;
            }
            finally
            {
                if(scopedMode)
                {
                    try
                    {
                        using var drop=connection.CreateCommand();
                        drop.CommandText="DROP TABLE IF EXISTS temp._search_scope;";
                        drop.ExecuteNonQuery();
                    }
                    catch { }
                }
            }
        },token);

    private Task<IReadOnlyList<CatalogueResult>?> ReadCompactBrowseAsync(Guid driveId,string volumeKey,string parentPath,
        CancellationToken token) => Task.Run<IReadOnlyList<CatalogueResult>?>(() =>
        {
            token.ThrowIfCancellationRequested();
            using var lease=OpenReadOnly(token,interactive:true);
            var connection=lease.Connection;
            using var root=connection.CreateCommand();
            root.CommandText="SELECT id FROM catalogue_roots WHERE drive_id=$drive AND volume_key=$volume;";
            root.Parameters.AddWithValue("$drive",driveId.ToString()); root.Parameters.AddWithValue("$volume",volumeKey);
            var found=root.ExecuteScalar(); if(found is null) return null;
            var rootId=Convert.ToInt64(found); long? parentId=null;
            foreach(var segment in parentPath.Split('/',StringSplitOptions.RemoveEmptyEntries))
            {
                using var resolve=connection.CreateCommand();
                resolve.CommandText="""
                    SELECT n.id FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                    WHERE n.root_id=$root AND n.generation=r.active_generation AND n.kind=$folder
                      AND (($parent IS NULL AND n.parent_id IS NULL) OR n.parent_id=$parent)
                      AND n.name=$name COLLATE NOCASE LIMIT 1;
                    """;
                resolve.Parameters.AddWithValue("$root",rootId); resolve.Parameters.AddWithValue("$folder",(int)CatalogueItemKind.Folder);
                resolve.Parameters.AddWithValue("$parent",parentId is null?DBNull.Value:parentId.Value);
                resolve.Parameters.AddWithValue("$name",segment);
                var next=resolve.ExecuteScalar(); if(next is null) return Array.Empty<CatalogueResult>();
                parentId=Convert.ToInt64(next);
            }
            using var command=connection.CreateCommand();
            command.CommandText="""
                SELECT n.name,n.kind,n.size,n.modified_at,d.name,v.label,v.last_mount_point,v.indexed_at,n.detail
                FROM catalogue_nodes n JOIN catalogue_roots r ON r.id=n.root_id
                JOIN drives d ON d.id=r.drive_id
                JOIN indexed_volumes v ON v.drive_id=r.drive_id AND v.volume_key=r.volume_key
                WHERE n.root_id=$root AND n.generation=r.active_generation
                  AND (($parent IS NULL AND n.parent_id IS NULL) OR n.parent_id=$parent)
                ORDER BY n.kind DESC,n.name COLLATE NOCASE LIMIT 2000;
                """;
            command.Parameters.AddWithValue("$root",rootId);
            command.Parameters.AddWithValue("$parent",parentId is null?DBNull.Value:parentId.Value);
            using var reader=command.ExecuteReader(); var result=new List<CatalogueResult>();
            while(reader.Read())
            {
                token.ThrowIfCancellationRequested(); var name=reader.GetString(0);
                var relative=parentPath.Length==0?name:parentPath+"/"+name;
                var entry=new CatalogueEntry(driveId,volumeKey,relative,parentPath,name,Path.GetExtension(name),
                    (CatalogueItemKind)reader.GetInt32(1),reader.GetInt64(2),DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(3)),
                    reader.IsDBNull(8)?null:reader.GetString(8));
                result.Add(new(entry,reader.GetString(4),reader.GetString(5),reader.GetString(6),ParseDate(reader.GetString(7))));
            }
            return result;
        },token);

    // Rotate over a bounded slice of cached paths without touching the source drive.
    public Task TrimSamplesAsync(CancellationToken token)=>WriteAsync(connection=>
    {
        token.ThrowIfCancellationRequested();
        using var tx=connection.BeginTransaction();
        using var command=connection.CreateCommand();
        command.Transaction=tx;
        command.CommandText="""
            CREATE TABLE IF NOT EXISTS sample_cleanup(id INTEGER PRIMARY KEY,cursor INTEGER NOT NULL);
            CREATE TEMP TABLE review AS
              SELECT d.rowid AS rid,d.*,r.id AS root,r.active_generation AS gen
              FROM duplicate_verification d LEFT JOIN catalogue_roots r USING(drive_id,volume_key)
              WHERE d.rowid>COALESCE((SELECT cursor FROM sample_cleanup WHERE id=1),0)
              ORDER BY d.rowid LIMIT 1024;
            WITH RECURSIVE walk(rid,root,gen,node,tail) AS (
              SELECT rid,root,gen,NULL,relative_path||'/' FROM review WHERE gen>0 AND level IN (3,4,5,6)
              UNION ALL
              SELECT w.rid,w.root,w.gen,n.id,substr(w.tail,instr(w.tail,'/')+1)
              FROM walk w CROSS JOIN catalogue_nodes n
              WHERE w.tail<>'' AND n.root_id=w.root AND n.generation=w.gen AND n.parent_id IS w.node
                AND n.name=substr(w.tail,1,instr(w.tail,'/')-1) COLLATE NOCASE
                AND n.name=substr(w.tail,1,instr(w.tail,'/')-1) COLLATE BINARY
            )
            DELETE FROM duplicate_verification WHERE rowid IN (
                SELECT rid FROM review WHERE level NOT IN (3,4,5,6) OR (gen>0 AND rid NOT IN
                    (SELECT w.rid FROM walk w JOIN catalogue_nodes n ON n.id=w.node
                     JOIN review r ON r.rid=w.rid WHERE w.tail='' AND n.kind=0 AND n.size=r.size
                      AND n.modified_at=(r.modified_at-621355968000000000)/10000000))
            );
            INSERT OR REPLACE INTO sample_cleanup SELECT 1,CASE WHEN count(*)<1024 THEN 0 ELSE max(rid) END FROM review;
            DROP TABLE temp.review;
            """;
        command.ExecuteNonQuery();
        tx.Commit();
        return Task.CompletedTask;
    },token);

    public Task<(long Free,long Total)> StorageUsageAsync(CancellationToken token)=>Task.Run(()=>
    {
        using var lease=OpenReadOnly(token);
        var connection=lease.Connection;
        using var cmd=connection.CreateCommand();
        long Read(string pragma){cmd.CommandText=pragma;return Convert.ToInt64(cmd.ExecuteScalar());}
        long page=Read("PRAGMA page_size;");
        return (page*Read("PRAGMA freelist_count;"),page*Read("PRAGMA page_count;"));
    },token);

    public sealed record StorageOptimizeResult(
        bool RanFullVacuum,
        bool RanIncrementalVacuum,
        long FreelistBytes,
        double FreelistRatio,
        long AutoVacuumMode);

    public static bool ShouldRunFullVacuum(
        long pageSize,
        long freelistCount,
        long pageCount,
        long minFreelistBytes = DefaultVacuumMinFreelistBytes,
        double minFreelistRatio = DefaultVacuumMinFreelistRatio)
    {
        if (pageSize <= 0 || pageCount <= 0 || freelistCount <= 0) return false;
        var freelistBytes = pageSize * freelistCount;
        var freelistRatio = (double)freelistCount / pageCount;
        return freelistBytes >= minFreelistBytes && freelistRatio >= minFreelistRatio;
    }

    public Task OptimizeStorageAsync(CancellationToken token) =>
        OptimizeStorageWithResultAsync(token);

    public long GetTotalDiskBytes()
    {
        long total = 0;
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                var info = new FileInfo(_path + suffix);
                if (info.Exists) total += info.Length;
            }
            catch { }
        }
        return total;
    }

    public async Task<long> CleanupStalePendingGenerationsAsync(CancellationToken token)
    {
        long deleted = 0;
        await WriteAsync(connection =>
        {
            token.ThrowIfCancellationRequested();
            deleted = CleanupStalePendingGenerationsCore(connection);
            return Task.CompletedTask;
        }, token);
        return deleted;
    }

    private long CleanupStalePendingGenerationsCore(SqliteConnection connection)
    {
        using var tx = connection.BeginTransaction();
        long deleted;
        using (var del = connection.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = """
                DELETE FROM catalogue_nodes
                WHERE root_id IN (SELECT id FROM catalogue_roots WHERE pending_generation IS NOT NULL)
                  AND generation <> (SELECT active_generation FROM catalogue_roots WHERE id = catalogue_nodes.root_id);
                """;
            deleted = del.ExecuteNonQuery();
        }
        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = tx;
            clear.CommandText = "UPDATE catalogue_roots SET pending_generation=NULL WHERE pending_generation IS NOT NULL;";
            clear.ExecuteNonQuery();
        }
        if (deleted > 0)
        {
            EnsureFtsTriggers(connection, tx);
            using var rebuildFts = connection.CreateCommand();
            rebuildFts.Transaction = tx;
            rebuildFts.CommandText = "INSERT INTO catalogue_nodes_fts(catalogue_nodes_fts) VALUES('rebuild');";
            rebuildFts.ExecuteNonQuery();
            _diagnosticLog?.Invoke($"Removed {deleted:N0} stale pending generation row(s) and rebuilt FTS index.");
        }
        tx.Commit();
        return deleted;
    }

    public async Task<StorageOptimizeResult> OptimizeStorageWithResultAsync(CancellationToken token)
    {
        StorageOptimizeResult result = new(false, false, 0, 0, 0);
        await WriteAsync(connection =>
        {
            token.ThrowIfCancellationRequested();
            var staleRemoved = CleanupStalePendingGenerationsCore(connection);

            // Prune orphaned or >90-day-old duplicate verification entries.
            using (var pruneDup = connection.CreateCommand())
            {
                pruneDup.CommandText = """
                    DELETE FROM duplicate_verification
                    WHERE (drive_id, volume_key) NOT IN (SELECT drive_id, volume_key FROM indexed_volumes)
                       OR (verified_at IS NOT NULL AND verified_at < $cutoff);
                    """;
                pruneDup.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-90).ToString("O"));
                pruneDup.ExecuteNonQuery();
            }

            using (var optimize = connection.CreateCommand())
            {
                optimize.CommandText = "PRAGMA optimize; PRAGMA wal_checkpoint(TRUNCATE);";
                optimize.ExecuteNonQuery();
            }

            long ReadPragma(string pragma)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = pragma;
                return Convert.ToInt64(cmd.ExecuteScalar());
            }

            var pageSize = ReadPragma("PRAGMA page_size;");
            var freelistCount = ReadPragma("PRAGMA freelist_count;");
            var pageCount = ReadPragma("PRAGMA page_count;");
            var autoVacuum = ReadPragma("PRAGMA auto_vacuum;");
            var freelistBytes = pageSize * freelistCount;
            var freelistRatio = pageCount > 0 ? (double)freelistCount / pageCount : 0.0;

            bool needsAutoVacuumUpgrade = autoVacuum != 2;

            if (!_featureFlags.ScaledVacuum)
            {
                if (freelistCount > 0 || staleRemoved > 0 || needsAutoVacuumUpgrade)
                {
                    token.ThrowIfCancellationRequested();
                    CloseAllReaders();
                    using var vacuum = connection.CreateCommand();
                    vacuum.CommandText = "PRAGMA auto_vacuum=INCREMENTAL; VACUUM; PRAGMA wal_checkpoint(TRUNCATE);";
                    vacuum.ExecuteNonQuery();
                    RunShrinkPragma(connection);
                    result = new(true, false, freelistBytes, freelistRatio, 2);
                }
                else
                {
                    result = new(false, false, freelistBytes, freelistRatio, autoVacuum);
                }
                return Task.CompletedTask;
            }

            if (staleRemoved > 0 ||
                ShouldRunFullVacuum(pageSize, freelistCount, pageCount, _vacuumMinFreelistBytes, _vacuumMinFreelistRatio))
            {
                token.ThrowIfCancellationRequested();
                CloseAllReaders();
                using var vacuum = connection.CreateCommand();
                vacuum.CommandText = "PRAGMA auto_vacuum=INCREMENTAL; VACUUM; PRAGMA wal_checkpoint(TRUNCATE);";
                vacuum.ExecuteNonQuery();
                RunShrinkPragma(connection);
                _diagnosticLog?.Invoke(
                    $"Full VACUUM completed (auto_vacuum=INCREMENTAL, stale={staleRemoved:N0}, freelist={freelistBytes / (1024 * 1024):N1} MB, {freelistRatio:P1} of pages).");
                result = new(true, false, freelistBytes, freelistRatio, 2);
            }
            else
            {
                var ranIncremental = false;
                if (autoVacuum == 2 && freelistCount > 0)
                {
                    token.ThrowIfCancellationRequested();
                    using var inc = connection.CreateCommand();
                    inc.CommandText = $"PRAGMA incremental_vacuum({IncrementalVacuumPages});";
                    inc.ExecuteNonQuery();
                    ranIncremental = true;
                }
                using var ckpt = connection.CreateCommand();
                ckpt.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                ckpt.ExecuteNonQuery();
                _diagnosticLog?.Invoke(
                    $"Skipped full VACUUM (freelist {freelistBytes / (1024 * 1024):N1} MB, {freelistRatio:P1}; thresholds {_vacuumMinFreelistBytes / (1024 * 1024):N0} MB and {_vacuumMinFreelistRatio:P0}).");
                result = new(false, ranIncremental, freelistBytes, freelistRatio, autoVacuum);
            }

            return Task.CompletedTask;
        }, token);
        return result;
    }

    public Task<string?> LoadDuplicateHashAsync(string driveId,string volumeKey,string relativePath,int level,long size,long modifiedTicks,CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested(); using var lease=OpenReadOnly(token); var connection=lease.Connection; using var command=connection.CreateCommand();
        command.CommandText="SELECT sample_hash FROM duplicate_verification WHERE drive_id=$d AND volume_key=$v AND relative_path=$p AND level=$l AND size=$s AND modified_at=$m;";
        command.Parameters.AddWithValue("$d",driveId); command.Parameters.AddWithValue("$v",volumeKey); command.Parameters.AddWithValue("$p",relativePath);
        command.Parameters.AddWithValue("$l",level); command.Parameters.AddWithValue("$s",size); command.Parameters.AddWithValue("$m",modifiedTicks);
        return command.ExecuteScalar() as string;
    },token);

    public Task SaveDuplicateHashAsync(string driveId,string volumeKey,string relativePath,int level,long size,long modifiedTicks,string hash,CancellationToken token) => WriteAsync(connection =>
    {
        using var command=connection.CreateCommand();
        command.CommandText="""
            INSERT INTO duplicate_verification(drive_id,volume_key,relative_path,level,size,modified_at,sample_hash,sha256,verified_at)
            VALUES($d,$v,$p,$l,$s,$m,$hash,$sha,$at)
            ON CONFLICT(drive_id,volume_key,relative_path,level) DO UPDATE SET size=excluded.size,modified_at=excluded.modified_at,
              sample_hash=excluded.sample_hash,sha256=excluded.sha256,verified_at=excluded.verified_at;
            """;
        command.Parameters.AddWithValue("$d",driveId); command.Parameters.AddWithValue("$v",volumeKey); command.Parameters.AddWithValue("$p",relativePath);
        command.Parameters.AddWithValue("$l",level); command.Parameters.AddWithValue("$s",size); command.Parameters.AddWithValue("$m",modifiedTicks);
        command.Parameters.AddWithValue("$hash",hash); command.Parameters.AddWithValue("$sha",level==2?hash:DBNull.Value); command.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery(); return Task.CompletedTask;
    },token);

    internal Task CacheSamplesAsync(List<(DuplicateFile File,long Stamp,string Hash)> rows,int level) =>
        WriteAsync(connection =>
        {
            using var tx=connection.BeginTransaction();
            using var command=connection.CreateCommand();
            command.Transaction=tx;
            command.CommandText="""
                INSERT INTO duplicate_verification(drive_id,volume_key,relative_path,level,size,modified_at,sample_hash)
                VALUES($d,$v,$p,$l,$s,$m,$h)
                ON CONFLICT(drive_id,volume_key,relative_path,level) DO UPDATE SET
                  size=excluded.size,modified_at=excluded.modified_at,sample_hash=excluded.sample_hash;
                """;
            var drive=command.Parameters.Add("$d",SqliteType.Text);
            var volume=command.Parameters.Add("$v",SqliteType.Text);
            var path=command.Parameters.Add("$p",SqliteType.Text);
            command.Parameters.AddWithValue("$l",level);
            var size=command.Parameters.Add("$s",SqliteType.Integer);
            var stamp=command.Parameters.Add("$m",SqliteType.Integer);
            var hash=command.Parameters.Add("$h",SqliteType.Text);
            command.Prepare();
            foreach(var row in rows)
            {
                drive.Value=row.File.DriveId;
                volume.Value=row.File.VolumeKey;
                path.Value=row.File.RelativePath;
                size.Value=row.File.Size;
                stamp.Value=row.Stamp;
                hash.Value=row.Hash;
                command.ExecuteNonQuery();
            }
            tx.Commit();
            return Task.CompletedTask;
        },CancellationToken.None);

    internal Task CacheIdentityHashesAsync(List<(uint VolumeSerial, string CacheKey, long Size, long ModifiedTicks, string Hash)> rows, int level) =>
        WriteAsync(connection =>
        {
            using var tx = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                INSERT INTO duplicate_hash_cache(volume_serial, cache_key, level, size, modified_ticks, hash, updated_at)
                VALUES($vs, $ck, $l, $s, $m, $h, $u)
                ON CONFLICT(volume_serial, cache_key, level) DO UPDATE SET
                  size=excluded.size, modified_ticks=excluded.modified_ticks, hash=excluded.hash, updated_at=excluded.updated_at;
                """;
            var vs = command.Parameters.Add("$vs", SqliteType.Integer);
            var ck = command.Parameters.Add("$ck", SqliteType.Text);
            command.Parameters.AddWithValue("$l", level);
            var sz = command.Parameters.Add("$s", SqliteType.Integer);
            var mod = command.Parameters.Add("$m", SqliteType.Integer);
            var h = command.Parameters.Add("$h", SqliteType.Text);
            var u = command.Parameters.Add("$u", SqliteType.Text);
            var now = DateTimeOffset.UtcNow.ToString("O");
            command.Prepare();
            foreach (var row in rows)
            {
                vs.Value = (long)row.VolumeSerial;
                ck.Value = row.CacheKey;
                sz.Value = row.Size;
                mod.Value = row.ModifiedTicks;
                h.Value = row.Hash;
                u.Value = now;
                command.ExecuteNonQuery();
            }
            tx.Commit();
            return Task.CompletedTask;
        }, CancellationToken.None);

    public Task<bool> HasSavedFingerprintsAsync(IReadOnlyCollection<string> driveIds, CancellationToken token) => Task.Run(() =>
    {
        if (driveIds.Count == 0) return false;
        token.ThrowIfCancellationRequested();
        using var lease = OpenReadOnly(token);
        using var command = lease.Connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM duplicate_verification WHERE drive_id IN (SELECT value FROM json_each($drives)) LIMIT 1);";
        command.Parameters.AddWithValue("$drives", JsonSerializer.Serialize(driveIds));
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }, token);

    private static Dictionary<long,string> ResolveParentPaths(SqliteConnection connection,IEnumerable<long?> initialParentIds,CancellationToken token)
    {
        var nodes=new Dictionary<long,(long? ParentId,string Name)>();
        var pending=new HashSet<long>();
        foreach(var id in initialParentIds)
            if(id is { } v) pending.Add(v);
        const int batchSize=500;
        while(pending.Count>0)
        {
            token.ThrowIfCancellationRequested();
            var toFetch=pending.ToList();
            pending.Clear();
            for(var i=0;i<toFetch.Count;i+=batchSize)
            {
                token.ThrowIfCancellationRequested();
                var count=Math.Min(batchSize,toFetch.Count-i);
                using var cmd=connection.CreateCommand();
                var placeholders=new string[count];
                for(var j=0;j<count;j++)
                {
                    var name=$"$id{j}";
                    placeholders[j]=name;
                    cmd.Parameters.AddWithValue(name,toFetch[i+j]);
                }
                cmd.CommandText=$"SELECT id,parent_id,name FROM catalogue_nodes WHERE id IN ({string.Join(',',placeholders)});";
                using var reader=cmd.ExecuteReader();
                while(reader.Read())
                {
                    var id=reader.GetInt64(0);
                    var parentId=reader.IsDBNull(1)?(long?)null:reader.GetInt64(1);
                    nodes[id]=(parentId,reader.GetString(2));
                    if(parentId is { } next && !nodes.ContainsKey(next)) pending.Add(next);
                }
            }
        }
        var paths=new Dictionary<long,string>(nodes.Count);
        var stack=new List<string>(16);
        foreach(var id in nodes.Keys)
        {
            if(paths.ContainsKey(id)) continue;
            stack.Clear();
            long? current=id;
            var guard=0;
            while(current is { } cid && guard++<512)
            {
                if(paths.TryGetValue(cid,out var cached))
                {
                    stack.Add(cached);
                    break;
                }
                if(!nodes.TryGetValue(cid,out var node)) break;
                stack.Add(node.Name);
                current=node.ParentId;
            }
            stack.Reverse();
            paths[id]=string.Join('/',stack);
        }
        return paths;
    }

    private static string ParentOf(string relativePath)
    {
        var separator=relativePath.LastIndexOf('/');
        return separator<0?string.Empty:relativePath[..separator];
    }
    private sealed class SqliteNoCaseComparer : IComparer<string>
    {
        public static SqliteNoCaseComparer Instance { get; }=new();
        public int Compare(string? left,string? right)
        {
            if(ReferenceEquals(left,right)) return 0;
            if(left is null) return -1;
            if(right is null) return 1;
            var length=Math.Min(left.Length,right.Length);
            for(var index=0;index<length;index++)
            {
                var a=left[index]; var b=right[index];
                if(a is >= 'A' and <= 'Z') a=(char)(a+32);
                if(b is >= 'A' and <= 'Z') b=(char)(b+32);
                var comparison=a.CompareTo(b); if(comparison!=0) return comparison;
            }
            return left.Length.CompareTo(right.Length);
        }
    }

    private Task<IReadOnlyList<CatalogueResult>> ReadEntriesAsync(string where,Guid? driveId,
        CatalogueItemKind? kind,string text,string? volumeKey,string? parentPath,int limit,CancellationToken token,
        string? afterName=null,int? afterRank=null,long? afterId=null,long? minimumSize=null,long? maximumSize=null,
        bool? onlineOnly=null,IReadOnlySet<Guid>? onlineDriveIds=null,int? afterMatchRank=null,
        IReadOnlyList<string>? extensions=null,long? modifiedAfterUnix=null,int offset=0,bool useOffset=false,bool excludeSystem=true,
        bool matchInFolderNames=false) =>
        Task.Run<IReadOnlyList<CatalogueResult>>(() =>
        {
            token.ThrowIfCancellationRequested();
            using var lease=OpenReadOnly(token);
        var connection=lease.Connection;
            using var command=connection.CreateCommand();
            var exts=(extensions??Array.Empty<string>()).Select(x=>x.TrimStart('.').ToLowerInvariant()).Where(x=>x.Length>0).ToArray();
            var modifiedAfterIso=modifiedAfterUnix is null?null:DateTimeOffset.FromUnixTimeSeconds(modifiedAfterUnix.Value).ToString("O");
            command.CommandText="""
                SELECT e.drive_id,e.volume_key,e.relative_path,e.parent_path,e.name,e.extension,e.kind,e.size,
                       e.modified_at,d.name,v.label,v.last_mount_point,v.indexed_at,e.rowid
                FROM catalogue_entries e
                JOIN drives d ON d.id=e.drive_id
                JOIN indexed_volumes v ON v.drive_id=e.drive_id AND v.volume_key=e.volume_key
                """+" "+where;
            command.Parameters.AddWithValue("$drive",driveId is null?DBNull.Value:driveId.Value.ToString());
            command.Parameters.AddWithValue("$kind",kind is null?DBNull.Value:(int)kind.Value);
            command.Parameters.AddWithValue("$text",text??string.Empty);
            command.Parameters.AddWithValue("$unicode",UsesUnicodeSearch(text)?1:0);
            command.Parameters.AddWithValue("$volume",volumeKey is null?DBNull.Value:volumeKey);
            command.Parameters.AddWithValue("$parent",parentPath is null?DBNull.Value:parentPath);
            command.Parameters.AddWithValue("$limit",limit);
            command.Parameters.AddWithValue("$offset",offset);
            command.Parameters.AddWithValue("$useOffset",useOffset?1:0);
            command.Parameters.AddWithValue("$hasExtensions",exts.Length>0?1:0);
            command.Parameters.AddWithValue("$extensions",JsonSerializer.Serialize(exts));
            command.Parameters.AddWithValue("$modifiedAfterIso",modifiedAfterIso is null?DBNull.Value:modifiedAfterIso);
            command.Parameters.AddWithValue("$excludeSystem",excludeSystem?1:0);
            command.Parameters.AddWithValue("$matchFolder",matchInFolderNames?1:0);
            command.Parameters.AddWithValue("$afterName",afterName is null?DBNull.Value:afterName);
            command.Parameters.AddWithValue("$afterRank",afterRank is null?DBNull.Value:afterRank.Value);
            command.Parameters.AddWithValue("$afterMatchRank",afterMatchRank is null?DBNull.Value:afterMatchRank.Value);
            command.Parameters.AddWithValue("$afterId",afterId is null?DBNull.Value:afterId.Value);
            command.Parameters.AddWithValue("$minimumSize",minimumSize is null?DBNull.Value:minimumSize.Value);
            command.Parameters.AddWithValue("$maximumSize",maximumSize is null?DBNull.Value:maximumSize.Value);
            command.Parameters.AddWithValue("$onlineOnly",onlineOnly is null?DBNull.Value:onlineOnly.Value?1:0);
            command.Parameters.AddWithValue("$onlineDrives",JsonSerializer.Serialize((onlineDriveIds??new HashSet<Guid>()).Select(x=>x.ToString())));
            using var reader=command.ExecuteReader();
            var result=new List<CatalogueResult>();
            while(reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var entry=new CatalogueEntry(Guid.Parse(reader.GetString(0)),reader.GetString(1),reader.GetString(2),
                    reader.GetString(3),reader.GetString(4),reader.GetString(5),(CatalogueItemKind)reader.GetInt32(6),
                    reader.GetInt64(7),ParseDate(reader.GetString(8)));
                result.Add(new(entry,reader.GetString(9),reader.GetString(10),reader.GetString(11),ParseDate(reader.GetString(12)),reader.GetInt64(13),1));
            }
            return result;
        },token);

    private static bool UsesUnicodeSearch(string? text)=>text?.Any(character=>character>127)==true;

    internal static void ConfigureCatalogueReader(SqliteConnection connection)
    {
        connection.Open();
        using var command=connection.CreateCommand();
        command.CommandText="PRAGMA trusted_schema=OFF;";
        command.ExecuteNonQuery();
    }
    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value,System.Globalization.CultureInfo.InvariantCulture);
    public async ValueTask DisposeAsync()
    {
        _disposed=true;
        _idleShrinkTimer.Dispose();
        _writes.Writer.TryComplete();
        await _writer;
        CloseAllReaders();
        // Best-effort WAL truncate on clean shutdown so catalogue.db-wal doesn't linger at 100+ MB.
        try
        {
            if (File.Exists(_path))
            {
                using var conn = new SqliteConnection(_connectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                cmd.ExecuteNonQuery();
            }
        }
        catch { }
    }
}


