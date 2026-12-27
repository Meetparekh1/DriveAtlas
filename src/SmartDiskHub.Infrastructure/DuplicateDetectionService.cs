using System.Buffers;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Microsoft.Data.Sqlite;
using SmartDiskHub.Application;
using SmartDiskHub.Domain;

namespace SmartDiskHub.Infrastructure;

/// <summary>Progressively screens same-size files and hashes all bytes only in Full mode.</summary>
public sealed class DuplicateDetectionService(
    ICatalogueRepository repository,
    string databasePath,
    ScanBudget? budget=null,
    FeatureFlags? featureFlags=null) : IDuplicateDetectionService
{
    private readonly string _databasePath=Path.GetFullPath(databasePath);
    private readonly FeatureFlags _featureFlags=featureFlags??FeatureFlags.Default;

    public Task<IReadOnlyList<DuplicateGroup>> FindCandidatesAsync(IReadOnlyDictionary<(string DriveId,string VolumeKey),string> volumes,IProgress<DuplicateScanProgress>? progress,CancellationToken token,DuplicateScanOptions? options=null)
        =>ScanAsync(volumes,progress,token,(options??new()) with { Mode=DuplicateMode.Quick });
    public Task<IReadOnlyList<DuplicateGroup>> VerifyCandidatesAsync(IReadOnlyDictionary<(string DriveId,string VolumeKey),string> volumes,IProgress<DuplicateScanProgress>? progress,CancellationToken token,DuplicateScanOptions? options=null)
        =>ScanAsync(volumes,progress,token,(options??new()) with { Mode=DuplicateMode.Full });

    public Task<IReadOnlyList<DuplicateGroup>> VerifyGroupsAsync(IReadOnlyList<DuplicateGroup> groups,IProgress<DuplicateScanProgress>? progress,CancellationToken token)
        =>Task.Run(()=>RunAsync(groups.Select(g=>g.Files.ToList()).ToList(),new(Mode:DuplicateMode.Full),progress,token,true),token);

    public async Task<IReadOnlyList<DuplicateGroup>> ScanAsync(IReadOnlyDictionary<(string DriveId,string VolumeKey),string> onlineVolumes,IProgress<DuplicateScanProgress>? progress,CancellationToken token,DuplicateScanOptions options)
    {
        if(options.Mode==DuplicateMode.Instant)
            return await LoadInstantGroupsAsync(onlineVolumes,options,progress,token).ConfigureAwait(false);
        var groups=await LoadSizeGroupsAsync(onlineVolumes,options,token).ConfigureAwait(false);
        return await Task.Run(()=>RunAsync(groups,options,progress,token,false),token).ConfigureAwait(false);
    }

    private Task<IReadOnlyList<DuplicateGroup>> LoadInstantGroupsAsync(
        IReadOnlyDictionary<(string DriveId,string VolumeKey),string> onlineVolumes,
        DuplicateScanOptions options,
        IProgress<DuplicateScanProgress>? progress,
        CancellationToken token) => Task.Run<IReadOnlyList<DuplicateGroup>>(() =>
    {
        token.ThrowIfCancellationRequested();
        progress?.Report(new(DuplicateScanStage.Sampling,0,0,"",0,Quick,null));
        using var connection=OpenRead();
        if(token.CanBeCanceled)
            SQLitePCL.raw.sqlite3_progress_handler(connection.Handle,4096,static state=>((CancellationToken)state).IsCancellationRequested?1:0,token);

        using var command=connection.CreateCommand();
        command.CommandText="""
            WITH selected(drive_id,volume_key) AS (
                SELECT json_extract(value,'$[0]'),json_extract(value,'$[1]') FROM json_each($online)
            ), latest AS (
                SELECT dv.drive_id,dv.volume_key,dv.relative_path,dv.size,dv.modified_at,dv.sample_hash,dv.level,dv.sha256,
                       ROW_NUMBER() OVER (PARTITION BY dv.drive_id,dv.volume_key,dv.relative_path ORDER BY dv.level DESC) AS rn
                FROM selected s
                JOIN duplicate_verification dv
                  ON dv.drive_id=s.drive_id AND dv.volume_key=s.volume_key
                WHERE dv.size >= $minimum AND dv.sample_hash IS NOT NULL AND dv.sample_hash <> ''
            ), deduped AS (
                SELECT drive_id,volume_key,relative_path,size,modified_at,sample_hash,level,sha256
                FROM latest WHERE rn=1
            ), dup_keys AS (
                SELECT size,sample_hash
                FROM deduped
                GROUP BY size,sample_hash
                HAVING COUNT(*)>1 AND ($crossDrive=0 OR MIN(drive_id)<>MAX(drive_id))
            )
            SELECT d.drive_id,d.volume_key,d.relative_path,d.size,d.modified_at,d.sample_hash,d.level,d.sha256
            FROM deduped d
            JOIN dup_keys k ON k.size=d.size AND k.sample_hash=d.sample_hash
            ORDER BY d.size DESC, d.sample_hash;
            """;
        command.Parameters.AddWithValue("$online",JsonSerializer.Serialize(onlineVolumes.Keys.Select(key=>new[]{key.DriveId,key.VolumeKey})));
        command.Parameters.AddWithValue("$minimum",Math.Max(0,options.MinimumSize));
        command.Parameters.AddWithValue("$crossDrive",options.CrossDriveOnly?1:0);

        using var reader=command.ExecuteReader();
        var buckets=new Dictionary<(long Size,string Hash),List<DuplicateFile>>();
        while(reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var drive=reader.GetString(0);
            var volume=reader.GetString(1);
            if(!onlineVolumes.TryGetValue((drive,volume),out var mount))continue;
            var relativePath=reader.GetString(2);
            if(!IsCataloguePath(relativePath))continue;
            var name=Path.GetFileName(relativePath);
            if(!options.IncludeSystemAndHidden && SystemFileFilter.IsExcludedEntry(name,relativePath,CatalogueItemKind.File))continue;
            var fullPath=Path.Combine(mount,relativePath.Replace('/',Path.DirectorySeparatorChar));
            if(options.IncludeFolders is { Count: > 0 } inc && !inc.Any(f => fullPath.StartsWith(f, StringComparison.OrdinalIgnoreCase)))continue;
            if(options.ExcludeFolders is { Count: > 0 } exc && exc.Any(f => fullPath.StartsWith(f, StringComparison.OrdinalIgnoreCase)))continue;

            var fileSize=reader.GetInt64(3);
            var modifiedTicks=reader.GetInt64(4);
            var sampleHash=reader.GetString(5);
            var level=reader.GetInt32(6);
            var sha256=reader.IsDBNull(7)?null:reader.GetString(7);
            var file=new DuplicateFile(drive,volume,relativePath,name,fileSize,mount,level==Full?sha256:null,true,null,true,modifiedTicks);
            var key=(fileSize,sampleHash);
            if(!buckets.TryGetValue(key,out var list))buckets[key]=list=[];
            list.Add(file);
        }

        var results=new List<DuplicateGroup>(buckets.Count);
        foreach(var list in buckets.Values)
        {
            if(list.Count<2)continue;
            if(options.CrossDriveOnly && list.All(f=>f.DriveId==list[0].DriveId))continue;
            results.Add(new DuplicateGroup(list[0].Size,list,false,DuplicateMode.Instant,true));
        }

        results.Sort((a,b)=>(b.Size*(b.Files.Count-1)).CompareTo(a.Size*(a.Files.Count-1)));
        budget?.Cache(true);
        progress?.Report(new(DuplicateScanStage.Sampling,results.Count,results.Count,"",0,Quick,null));
        return results;
    },token);

    private const int Quick = 4, Balanced = 5, Full = 6;
    private sealed class Bucket(List<DuplicateFile> files)
    {
        public int Remaining=files.Count;
        public readonly Dictionary<string,List<DuplicateFile>> Matches=new();
        public readonly List<DuplicateFile> Files=files;
        public bool Missing;
    }
    private sealed class Work(Bucket bucket,DuplicateFile file)
    {
        public readonly Bucket Bucket=bucket;
        public readonly DuplicateFile File=file;
        public long Stamp;
        public string? Hash;
        public bool Fresh;
        public bool FromCache;
        public uint VolumeSerial;
        public string? CacheKey;
    }

    private async Task<IReadOnlyList<DuplicateGroup>> RunAsync(List<List<DuplicateFile>> groups,DuplicateScanOptions options,
        IProgress<DuplicateScanProgress>? progress,CancellationToken token,bool selected)
    {
        var instant=options.Mode==DuplicateMode.Instant;
        int[] levels=selected?[Full]:instant?[Quick]:options.Mode switch
        {
            DuplicateMode.Quick=>[Quick],
            DuplicateMode.Balanced=>[Quick,Balanced],
            _=>[Quick,Balanced,Full]
        };
        var result=new List<DuplicateGroup>();
        var stamps=new Dictionary<(string DriveId,string VolumeKey,string RelativePath),long>();
        long skipped=0;
        using var connection=OpenRead();
        using var lookup=connection.CreateCommand();
        lookup.CommandText="""
            SELECT modified_at,sample_hash FROM duplicate_verification
            WHERE drive_id=$d AND volume_key=$v AND relative_path=$p AND size=$s
            ORDER BY level DESC LIMIT 1
            """;
        var drive=lookup.Parameters.Add("$d",SqliteType.Text);
        var volume=lookup.Parameters.Add("$v",SqliteType.Text);
        var path=lookup.Parameters.Add("$p",SqliteType.Text);
        var size=lookup.Parameters.Add("$s",SqliteType.Integer);
        lookup.Prepare();

        using var idLookup=connection.CreateCommand();
        idLookup.CommandText="""
            SELECT size,modified_ticks,hash FROM duplicate_hash_cache
            WHERE volume_serial=$vs AND cache_key=$ck AND level=$l
            """;
        var vsParam=idLookup.Parameters.Add("$vs",SqliteType.Integer);
        var ckParam=idLookup.Parameters.Add("$ck",SqliteType.Text);
        var lvlParam=idLookup.Parameters.Add("$l",SqliteType.Integer);
        idLookup.Prepare();

        foreach(var level in levels)
        {
            token.ThrowIfCancellationRequested();
            if(groups.Count==0) break;
            var final=level==levels[^1];
            var stage=level==Full?DuplicateScanStage.Verifying:DuplicateScanStage.Sampling;
            var next=new List<List<DuplicateFile>>();
            var pending=new List<DuplicateGroup>();
            var timer=Stopwatch.StartNew();
            long completed=0,total=groups.Sum(g=>(long)g.Count);
            void Report(string name)
            {
                if(progress is null)return;
                progress.Report(new(stage,completed,total,name,skipped,level,pending.Count==0?null:pending.ToArray()));
                pending.Clear();
                timer.Restart();
            }
            Report("");
            void Emit(List<DuplicateFile> files)
            {
                if(files.Count<2 || options.CrossDriveOnly && files.All(f=>f.DriveId==files[0].DriveId)) return;
                var cached = files.Any(f => f.FromCache);
                if(!final && ((level == Quick && files[0].Size <= 8192) || (level == Balanced && files[0].Size <= 1_048_576)) && options.Mode != DuplicateMode.Exact)
                {
                    var small=new DuplicateGroup(files[0].Size,files,false,options.Mode,cached);
                    result.Add(small);
                    pending.Add(small);
                }
                else if(!final) next.Add(files);
                else
                {
                    var group=new DuplicateGroup(files[0].Size,files,level==Full,options.Mode,cached);
                    result.Add(group);
                    pending.Add(group);
                }
            }

            var work=groups.Select(g=>new Bucket(g)).SelectMany(b=>b.Files.Select(f=>new Work(b,f)));
            foreach(var disk in work.GroupBy(w=>w.File.DriveId))
            {
                var workers=Math.Clamp(options.Workers?.GetValueOrDefault(disk.Key)??1,1,8);
                // Keep nearby directory entries together on rotating and unknown media.
                IEnumerable<Work> ordered=workers==1&&!instant?disk.OrderBy(w=>w.File.VolumeKey).ThenBy(w=>w.File.RelativePath,StringComparer.OrdinalIgnoreCase):disk;
                var cache=new List<(DuplicateFile File,long Stamp,string Hash)>(5000);
                var idCache=new List<(uint VolumeSerial,string CacheKey,long Size,long ModifiedTicks,string Hash)>(5000);
                var cacheLock=new object();
                var dbLock=new object();
                var checkpoint=Stopwatch.StartNew();
                try
                {
                    foreach(var batch in ordered.Chunk(level==Full?workers*2:256))
                    {
                        token.ThrowIfCancellationRequested();
                        if(instant)
                        {
                            using var snapshot=connection.BeginTransaction(deferred:true);
                            lookup.Transaction=snapshot;
                            foreach(var item in batch)
                            {
                                var f=item.File;
                                drive.Value=f.DriveId;
                                volume.Value=f.VolumeKey;
                                path.Value=f.RelativePath;
                                size.Value=f.Size;
                                using var reader=lookup.ExecuteReader();
                                if(reader.Read())
                                {
                                    item.Stamp=reader.GetInt64(0);
                                    if(f.IndexedSeconds is null || f.IndexedSeconds==(item.Stamp-DateTime.UnixEpoch.Ticks)/TimeSpan.TicksPerSecond)
                                    {
                                        item.Hash=reader.GetString(1);
                                        item.FromCache=true;
                                    }
                                }
                            }
                            snapshot.Commit();
                            lookup.Transaction=null;
                        }
                        if(!instant && budget is not null && budget.Paused) await budget.WaitAsync(0,token);
                        if(!instant)
                        await Parallel.ForEachAsync(batch,new ParallelOptions { MaxDegreeOfParallelism=workers,CancellationToken=token },
                            async (item,ct)=>
                            {
                                var file=item.File;
                                var name=FullPath(file);
                                try
                                {
                                    var info=new FileInfo(name);
                                    if(!info.Exists || info.Length!=file.Size || (info.Attributes&NoContent)!=0)return;
                                    if(!options.IncludeSystemAndHidden && (info.Attributes & (FileAttributes.System | FileAttributes.Hidden)) != 0)return;
                                    var stamp=info.LastWriteTimeUtc.Ticks;
                                    var stampKey=(file.DriveId,file.VolumeKey,file.RelativePath);
                                    if(stamps.TryGetValue(stampKey,out var previous)&&previous!=stamp)return;
                                    item.Stamp=stamp;

                                    using var handle=OpenHandle(name,file.Size,level==Quick);
                                    if(!selected && WindowsStorageTopology.TryGetHashCacheIdentity(handle, file.MountPoint, file.RelativePath, out var volSerial, out var cacheKey, out _))
                                    {
                                        item.VolumeSerial=volSerial;
                                        item.CacheKey=cacheKey;
                                        string? cachedHash = null;
                                        lock(dbLock)
                                        {
                                            vsParam.Value=(long)volSerial;
                                            ckParam.Value=cacheKey;
                                            lvlParam.Value=level;
                                            using var r=idLookup.ExecuteReader();
                                            if(r.Read() && r.GetInt64(0)==file.Size && r.GetInt64(1)==stamp)
                                                cachedHash=r.GetString(2);
                                        }
                                        if(cachedHash is not null)
                                        {
                                            budget?.Cache(true);
                                            item.Hash=cachedHash;
                                            item.FromCache=true;
                                            return;
                                        }
                                    }

                                    budget?.Cache(false);
                                    var driveMaxBps = ResolveHashingCapBytesPerSecond(options, file.DriveId);
                                    var hash=level switch
                                    {
                                        Quick=>await ReadQuickAsync(handle,file.Size,ct),
                                        Balanced=>file.Size<=1_048_576
                                            ? await FullHashAsync(handle,options.ReadBufferBytes,ct,driveMaxBps)
                                            : await SampleAsync(handle,file.Size,65536,16,ct),
                                        _=>await FullHashAsync(handle,options.ReadBufferBytes,ct,driveMaxBps)
                                    };
                                    if(RandomAccess.GetLength(handle)!=file.Size||File.GetLastWriteTimeUtc(handle).Ticks!=stamp)return;
                                    item.Hash=hash;
                                    item.Fresh=true;
                                }
                                catch(IOException) { }
                                catch(UnauthorizedAccessException) { }
                            }).ConfigureAwait(false);

                        foreach(var item in batch)
                        {
                            var b=item.Bucket;
                            var file=item.File;
                            if(item.Hash is { } hash)
                            {
                                if(instant)budget?.Cache(true);
                                if(item.Fresh)
                                {
                                    cache.Add((file,item.Stamp,hash));
                                    if(item.VolumeSerial!=0 && item.CacheKey is not null)
                                        idCache.Add((item.VolumeSerial,item.CacheKey,file.Size,item.Stamp,hash));
                                }
                                if(!final)stamps[(file.DriveId,file.VolumeKey,file.RelativePath)]=item.Stamp;
                                if(!b.Matches.TryGetValue(hash,out var matches))b.Matches[hash]=matches=[];
                                var updated = file with { Sha256 = level==Full ? hash : file.Sha256, FromCache = item.FromCache, LastWriteUtcTicks = item.Stamp };
                                matches.Add(updated);
                            }
                            else if(instant){b.Missing=true;budget?.Cache(false);}
                            else skipped++;
                            if(--b.Remaining==0 && !options.WarmIndex)
                            {
                                foreach(var matches in b.Matches.Values)Emit(matches);
                                b.Matches.Clear();
                            }
                        }
                        completed+=batch.Length;
                        if(cache.Count>=5000 || (cache.Count>0 && checkpoint.ElapsedMilliseconds>=2000))
                        {
                            await FlushAsync();
                            checkpoint.Restart();
                        }
                        if(timer.ElapsedMilliseconds>=150)Report(instant?"":FullPath(batch[^1].File));
                    }
                }
                finally { await FlushAsync(); }

                async Task FlushAsync()
                {
                    if(cache.Count>0)
                    {
                        if(repository is CatalogueRepository catalogue)await catalogue.CacheSamplesAsync(cache,level);
                        else foreach(var (f,stamp,hash) in cache)
                            await repository.SaveDuplicateHashAsync(f.DriveId,f.VolumeKey,f.RelativePath,level,f.Size,stamp,hash,CancellationToken.None);
                        cache.Clear();
                    }
                    if(idCache.Count>0 && repository is CatalogueRepository catRepo)
                    {
                        await catRepo.CacheIdentityHashesAsync(idCache,level);
                        idCache.Clear();
                    }
                }
            }
            Report("");
            groups=next;
        }
        return result;
    }

    private async Task<List<List<DuplicateFile>>> LoadSizeGroupsAsync(IReadOnlyDictionary<(string DriveId,string VolumeKey),string> onlineVolumes,DuplicateScanOptions options,CancellationToken token) => await Task.Run(() =>
    {
        token.ThrowIfCancellationRequested(); using var connection=OpenRead();
        if(token.CanBeCanceled) SQLitePCL.raw.sqlite3_progress_handler(connection.Handle,4096,static state=>((CancellationToken)state).IsCancellationRequested?1:0,token);
        using var command=connection.CreateCommand();
        command.CommandText="""
            WITH RECURSIVE online(drive_id,volume_key) AS (SELECT json_extract(value,'$[0]'),json_extract(value,'$[1]') FROM json_each($online)), files AS MATERIALIZED (
              SELECT r.drive_id,r.volume_key,n.name,n.size,n.id node_id,n.parent_id,NULL legacy_path,n.modified_at FROM online o JOIN catalogue_roots r USING(drive_id,volume_key) JOIN catalogue_nodes n ON n.root_id=r.id AND n.generation=r.active_generation WHERE n.kind=0 AND n.size >= $minimum
              UNION ALL SELECT e.drive_id,e.volume_key,e.name,e.size,NULL,NULL,e.relative_path,NULL FROM online o JOIN catalogue_entries e USING(drive_id,volume_key) WHERE e.kind=0 AND e.size >= $minimum AND NOT EXISTS(SELECT 1 FROM catalogue_roots r WHERE r.drive_id=e.drive_id AND r.volume_key=e.volume_key AND r.active_generation>0)
            ), candidates AS MATERIALIZED (SELECT * FROM files WHERE size IN (SELECT size FROM files GROUP BY size HAVING COUNT(*)>1 AND ($crossDrive=0 OR MIN(drive_id)<>MAX(drive_id)))), paths(node_id,parent_id,relative_path) AS (
              SELECT node_id,parent_id,name FROM candidates WHERE node_id IS NOT NULL UNION ALL SELECT p.node_id,n.parent_id,n.name||'/'||p.relative_path FROM paths p CROSS JOIN catalogue_nodes n ON n.id=p.parent_id
            ) SELECT c.drive_id,c.volume_key,c.name,p.relative_path,c.size,c.modified_at FROM paths p JOIN candidates c USING(node_id) WHERE p.parent_id IS NULL UNION ALL SELECT drive_id,volume_key,name,legacy_path,size,modified_at FROM candidates WHERE legacy_path IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$online",JsonSerializer.Serialize(onlineVolumes.Keys.Select(key=>new[]{key.DriveId,key.VolumeKey}))); command.Parameters.AddWithValue("$minimum",Math.Max(0,options.MinimumSize)); command.Parameters.AddWithValue("$crossDrive",options.CrossDriveOnly?1:0);
        using var reader=command.ExecuteReader(); var groups=new Dictionary<long,List<DuplicateFile>>();
        while(reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var drive=reader.GetString(0);
            var volume=reader.GetString(1);
            if(!onlineVolumes.TryGetValue((drive,volume),out var mount))continue;
            var relativePath=reader.GetString(3);
            if(!IsCataloguePath(relativePath))continue;
            var name=reader.GetString(2);
            if(!options.IncludeSystemAndHidden && SystemFileFilter.IsExcludedEntry(name,relativePath,CatalogueItemKind.File))continue;
            var fullPath=Path.Combine(mount,relativePath.Replace('/',Path.DirectorySeparatorChar));
            if(options.IncludeFolders is { Count: > 0 } inc && !inc.Any(f => fullPath.StartsWith(f, StringComparison.OrdinalIgnoreCase)))continue;
            if(options.ExcludeFolders is { Count: > 0 } exc && exc.Any(f => fullPath.StartsWith(f, StringComparison.OrdinalIgnoreCase)))continue;
            var file=new DuplicateFile(drive,volume,relativePath,name,reader.GetInt64(4),
                mount,null,true,reader.IsDBNull(5)?null:reader.GetInt64(5));
            if(!groups.TryGetValue(file.Size,out var group))groups[file.Size]=group=[];
            group.Add(file);
        }
        return groups.Values
            .Where(g=>g.Count>1 && (!options.CrossDriveOnly || g.Select(f=>f.DriveId).Distinct().Count()>1))
            .OrderByDescending(g=>g[0].Size * (g.Count - 1))
            .ToList();
    },token).ConfigureAwait(false);

    private const FileAttributes NoContent=FileAttributes.Offline|FileAttributes.ReparsePoint|(FileAttributes)0x440000;
    private async Task<string> ReadQuickAsync(SafeFileHandle handle,long size,CancellationToken token)
    {
        if (size <= 8192)
        {
            var len = (int)size;
            var buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, len));
            try
            {
                var read = 0;
                while (read < len)
                {
                    if (budget is not null) await budget.WaitAsync(len - read, token);
                    int n = await RandomAccess.ReadAsync(handle, buf.AsMemory(read, len - read), read, token).ConfigureAwait(false);
                    if (n == 0) throw new EndOfStreamException();
                    budget?.CountRead(n);
                    read += n;
                }
                return Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, len)));
            }
            finally { ArrayPool<byte>.Shared.Return(buf); }
        }

        // First 4 KB + last 4 KB
        var combined = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            var readHead = 0;
            while (readHead < 4096)
            {
                if (budget is not null) await budget.WaitAsync(4096 - readHead, token);
                int n = await RandomAccess.ReadAsync(handle, combined.AsMemory(readHead, 4096 - readHead), readHead, token).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                budget?.CountRead(n);
                readHead += n;
            }
            var tailOffset = size - 4096;
            var readTail = 0;
            while (readTail < 4096)
            {
                if (budget is not null) await budget.WaitAsync(4096 - readTail, token);
                int n = await RandomAccess.ReadAsync(handle, combined.AsMemory(4096 + readTail, 4096 - readTail), tailOffset + readTail, token).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                budget?.CountRead(n);
                readTail += n;
            }
            return Convert.ToHexString(SHA256.HashData(combined.AsSpan(0, 8192)));
        }
        finally { ArrayPool<byte>.Shared.Return(combined); }
    }

    private static SafeFileHandle OpenHandle(string path,long size,bool prefix)
    {
        var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,prefix?FileOptions.None:FileOptions.Asynchronous|FileOptions.RandomAccess);
        if(RandomAccess.GetLength(handle)!=size){handle.Dispose();throw new IOException("The file size changed after indexing.");}return handle;
    }
    private static long[] Offsets(long size,int block,int count)
    {
        if(count==1 || size<=block)return [0];count=Math.Min(count,(int)Math.Min(int.MaxValue,1+(size-1)/block));var offsets=new long[count];for(var i=0;i<count;i++)offsets[i]=(size-block)*i/(count-1);return offsets;
    }
    private async Task<string> SampleAsync(SafeFileHandle handle,long size,int block,int count,CancellationToken token)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=ArrayPool<byte>.Shared.Rent(block);
        try
        {
            foreach(var offset in Offsets(size,block,count))
            {
                token.ThrowIfCancellationRequested();var length=(int)Math.Min(block,size-offset);var read=0;
                if(budget is not null)await budget.WaitAsync(length,token);
                while(read<length){var n=await RandomAccess.ReadAsync(handle,buffer.AsMemory(read,length-read),offset+read,token).ConfigureAwait(false);if(n==0)throw new EndOfStreamException();budget?.CountRead(n);read+=n;}
                hash.AppendData(buffer,0,read);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
    private int ResolveHashingCapBytesPerSecond(DuplicateScanOptions options, string driveId)
    {
        if (!_featureFlags.HashingIoCap || !options.LimitHashingReadSpeed) return 0;
        if (options.MaxHashingBytesPerSecondByDrive is not null &&
            options.MaxHashingBytesPerSecondByDrive.TryGetValue(driveId, out var driveBps) &&
            driveBps > 0)
            return driveBps;
        return options.MaxHashingBytesPerSecond > 0 ? options.MaxHashingBytesPerSecond : 0;
    }

    private async Task<string> FullHashAsync(SafeFileHandle handle, int readBufferBytes, CancellationToken token, int maxBytesPerSecond = 0)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var length=RandomAccess.GetLength(handle);
        var chunkSize=(int)Math.Clamp(readBufferBytes, 4096, Math.Max(4096, length));
        var buffer=ArrayPool<byte>.Shared.Rent(chunkSize);
        long offset=0;
        var capActive = maxBytesPerSecond > 0;
        var sw = capActive ? Stopwatch.StartNew() : null;
        try
        {
            while(offset<length)
            {
                token.ThrowIfCancellationRequested();
                int size=(int)Math.Min(chunkSize,length-offset);
                if(budget is not null)await budget.WaitAsync(size,token);
                var read=await RandomAccess.ReadAsync(handle,buffer.AsMemory(0,size),offset,token).ConfigureAwait(false);
                if(read==0)throw new EndOfStreamException();
                budget?.CountRead(read);
                hash.AppendData(buffer,0,read);
                offset+=read;
                if(capActive && sw is not null && offset<length)
                {
                    var expectedMs = (offset * 1000.0) / maxBytesPerSecond;
                    var delayMs = expectedMs - sw.Elapsed.TotalMilliseconds;
                    if(delayMs >= 4.0)
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(delayMs, 1000.0)), token).ConfigureAwait(false);
                }
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<string> ComputeFullSha256Async(string filePath, int bufferBytes = 256 * 1024, CancellationToken token = default)
    {
        using var handle = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var length = RandomAccess.GetLength(handle);
        var chunkSize = (int)Math.Clamp(bufferBytes, 4096, Math.Max(4096, length));
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        long offset = 0;
        try
        {
            while (offset < length)
            {
                token.ThrowIfCancellationRequested();
                int size = (int)Math.Min(chunkSize, length - offset);
                var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, size), offset, token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                hash.AppendData(buffer, 0, read);
                offset += read;
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    private static readonly char[] PathSeparators=['/','\\'];
    private static readonly char[] InvalidFileNameCharacters=Path.GetInvalidFileNameChars();
    private static bool IsCataloguePath(string path) => path.Split(PathSeparators).All(segment =>
        segment.Length>0 && !segment.EndsWith('.') && !segment.EndsWith(' ') &&
        segment.IndexOfAny(InvalidFileNameCharacters)<0);

    private static string FullPath(DuplicateFile file)=>Path.Combine(file.MountPoint,file.RelativePath.Replace('/',Path.DirectorySeparatorChar));
    private SqliteConnection OpenRead()
    {
        var connection=new SqliteConnection(new SqliteConnectionStringBuilder
            {DataSource=_databasePath,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString());
        try
        {
            CatalogueRepository.ConfigureCatalogueReader(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

}

