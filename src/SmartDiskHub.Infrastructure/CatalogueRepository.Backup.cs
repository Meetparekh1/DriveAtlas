using Microsoft.Data.Sqlite;

namespace SmartDiskHub.Infrastructure;

public sealed partial class CatalogueRepository
{
    public Task BackupAsync(string destination,CancellationToken token) => WriteAsync(connection =>
    {
        token.ThrowIfCancellationRequested();
        BackupTo(connection,Path.GetFullPath(destination));
        return Task.CompletedTask;
    },token);

    public Task RestoreAsync(string backupPath,CancellationToken token) => WriteAsync(connection =>
    {
        token.ThrowIfCancellationRequested();
        var sourcePath=Path.GetFullPath(backupPath);
        if(sourcePath.Equals(_path,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select a separate catalogue backup file.");
        using var source=new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource=sourcePath,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=5 }.ToString());
        ConfigureCatalogueReader(source);
        using var snapshot=source.BeginTransaction(deferred:true);
        using var check=source.CreateCommand();
        check.Transaction=snapshot;
        check.CommandText="PRAGMA user_version;";
        var version=Convert.ToInt32(check.ExecuteScalar());
        if(version is <8 or >CurrentSchemaVersion)
            throw new InvalidDataException($"Restore requires a Smart Disk HUB backup between schema 8 and {CurrentSchemaVersion}.");
        check.CommandText="""
            SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE type='view')
                OR EXISTS(SELECT 1 FROM sqlite_schema WHERE type='trigger' AND name NOT IN ('tr_nodes_fts_ai','tr_nodes_fts_ad','tr_nodes_fts_au'))
                OR EXISTS(SELECT 1 FROM pragma_table_list WHERE type IN ('virtual','shadow')
                    AND name<>'catalogue_nodes_fts' AND name NOT LIKE 'catalogue_nodes_fts_%');
            """;
        if(Convert.ToInt32(check.ExecuteScalar())!=0)
            throw new InvalidDataException("The backup contains database objects that Smart Disk HUB does not use.");
        check.CommandText="""
            SELECT COUNT(*) FROM sqlite_schema WHERE type='table' AND name IN
              ('drives','volumes','indexed_volumes','catalogue_entries','catalogue_roots','catalogue_nodes',
               'duplicate_verification','usn_checkpoints');
            """;
        if(Convert.ToInt32(check.ExecuteScalar())!=8)
            throw new InvalidDataException("The backup is missing required catalogue tables.");
        check.CommandText="PRAGMA integrity_check;";
        if(!string.Equals(check.ExecuteScalar() as string,"ok",StringComparison.Ordinal))
            throw new InvalidDataException("SQLite reported an integrity problem in the backup.");
        check.CommandText="PRAGMA foreign_key_check;";
        if(check.ExecuteScalar() is not null)
            throw new InvalidDataException("The backup contains broken catalogue references.");
        token.ThrowIfCancellationRequested();
        var folder=Path.Combine(Path.GetDirectoryName(_path)!,"backups");
        Directory.CreateDirectory(folder);
        var safety=Path.Combine(folder,$"catalogue-before-restore-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.db");
        BackupTo(connection,safety);
        token.ThrowIfCancellationRequested();
        CloseAllReaders();
        source.BackupDatabase(connection);
        return Task.CompletedTask;
    },token);

    private static void BackupTo(SqliteConnection source,string destination)
    {
        // Refuse existing paths, including a live catalogue or an existing backup.
        using(var reservation=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None)) { }
        try
        {
            using var command=source.CreateCommand();
            command.CommandText="VACUUM INTO $destination;";
            command.Parameters.AddWithValue("$destination",destination);
            command.ExecuteNonQuery();
            PruneOldBackups(Path.GetDirectoryName(destination));
        }
        catch
        {
            try { File.Delete(destination); }
            catch(IOException) { }
            catch(UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void PruneOldBackups(string? backupDir, int keepLatest = 2)
    {
        if (string.IsNullOrWhiteSpace(backupDir) || !Directory.Exists(backupDir)) return;
        try
        {
            var files = new DirectoryInfo(backupDir)
                .GetFiles("*.db")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(keepLatest)
                .ToList();
            foreach (var old in files)
            {
                try { old.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
