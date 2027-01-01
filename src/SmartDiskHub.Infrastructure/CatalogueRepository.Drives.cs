using System.Text.Json;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

public sealed partial class CatalogueRepository
{
    public Task<DriveHealthBaseline?> LoadHealthBaselineAsync(Guid drive,CancellationToken token)=>Task.Run(()=>
    {
        using var lease=OpenReadOnly(token);
        var connection=lease.Connection;
        using var command=connection.CreateCommand();
        command.CommandText="SELECT observed_at,reading FROM drive_health_baselines WHERE drive_id=$drive;";
        command.Parameters.AddWithValue("$drive",drive.ToString());
        using var reader=command.ExecuteReader();
        return reader.Read() && JsonSerializer.Deserialize<DriveHealthReading>(reader.GetString(1)) is { } reading
            ?new DriveHealthBaseline(ParseDate(reader.GetString(0)),reading):null;
    },token);

    public Task SaveHealthBaselineAsync(Guid drive,DriveHealthBaseline baseline,CancellationToken token)=>WriteAsync(connection=>
    {
        using var command=connection.CreateCommand();
        command.CommandText="""
            INSERT OR IGNORE INTO drive_health_baselines(drive_id,observed_at,reading)
            SELECT id,$time,$reading FROM drives WHERE id=$drive;
            """;
        command.Parameters.AddWithValue("$drive",drive.ToString());
        command.Parameters.AddWithValue("$time",baseline.ObservedAt.ToString("O"));
        command.Parameters.AddWithValue("$reading",JsonSerializer.Serialize(baseline.Reading));
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    },token);
    public Task RenameDriveAsync(Guid drive,string name,CancellationToken token)=>WriteAsync(connection =>
    {
        using var command=connection.CreateCommand();
        command.CommandText="UPDATE drives SET name=$name WHERE id=$drive;";
        command.Parameters.AddWithValue("$name",name);
        command.Parameters.AddWithValue("$drive",drive.ToString());
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    },token);

    public Task ForgetCatalogueAsync(Guid drive,string? volume,CancellationToken token)=>WriteAsync(connection =>
    {
        using var tx=connection.BeginTransaction();
        using var command=connection.CreateCommand(); command.Transaction=tx;
        command.CommandText="""
            DELETE FROM catalogue_entries WHERE drive_id=$drive AND ($volume IS NULL OR volume_key=$volume);
            DELETE FROM catalogue_nodes WHERE root_id IN (SELECT id FROM catalogue_roots WHERE drive_id=$drive AND ($volume IS NULL OR volume_key=$volume));
            DELETE FROM catalogue_roots WHERE drive_id=$drive AND ($volume IS NULL OR volume_key=$volume);
            DELETE FROM indexed_volumes WHERE drive_id=$drive AND ($volume IS NULL OR volume_key=$volume);
            DELETE FROM duplicate_verification WHERE drive_id=$drive AND ($volume IS NULL OR volume_key=$volume);
            DELETE FROM volumes WHERE drive_id=$drive AND $volume IS NULL;
            DELETE FROM drives WHERE id=$drive AND $volume IS NULL;
            """;
        command.Parameters.AddWithValue("$drive",drive.ToString());
        command.Parameters.AddWithValue("$volume",(object?)volume??DBNull.Value);
        command.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        tx.Commit();
        // Reclaim space gradually and truncate WAL after forgetting a drive/volume.
        try
        {
            using var reclaim = connection.CreateCommand();
            reclaim.CommandText = "PRAGMA incremental_vacuum(200); PRAGMA wal_checkpoint(TRUNCATE);";
            reclaim.ExecuteNonQuery();
        }
        catch { }
        return Task.CompletedTask;
    },token);
}
