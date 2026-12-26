using System.Diagnostics;

namespace SmartDiskHub.Infrastructure;

public enum DriveProfile { Balanced, Performance, Eco, Preservation }

// Shared across all readers of a single operation. Reservations use monotonic time.
public sealed class ScanBudget(DriveProfile profile=DriveProfile.Balanced,int limitMiB=0)
{
    private readonly object _sync=new();
    private long _next,_read,_hits,_misses;
    private volatile bool _warm,_background;
    private volatile int _pause;
    public long ReadBytes=>Interlocked.Read(ref _read);
    public long Hits=>Interlocked.Read(ref _hits);
    public long Misses=>Interlocked.Read(ref _misses);
    public bool Paused=>_pause!=0;
    public bool Warm=>_warm;
    public int Readers(int normal)=>profile switch
    {
        DriveProfile.Preservation=>1,
        DriveProfile.Eco=>Math.Min(2,normal),
        DriveProfile.Performance when normal>=4=>6,
        _=>normal
    };
    public int RateMiB
    {
        get
        {
            int cap=limitMiB>0?limitMiB:profile switch { DriveProfile.Eco=>64,DriveProfile.Preservation=>16,_=>0 };
            if(_background && profile!=DriveProfile.Performance)cap=cap==0?48:Math.Min(cap,48);
            if(_warm)cap=cap==0?16:Math.Min(cap,16);
            return cap;
        }
    }

    public void Observe(bool background,int? hottest,int threshold)
    {
        _background=background;
        if(hottest is null)return; // Never release an existing thermal stop on a failed sensor read.
        _warm=hottest>=threshold-5;
        if(hottest>=threshold)_pause=1;
        else if(hottest<=threshold-5)_pause=0;
    }

    public void CountRead(int count)=>Interlocked.Add(ref _read,count);
    public void Cache(bool hit)
    {
        if(hit)Interlocked.Increment(ref _hits);
        else Interlocked.Increment(ref _misses);
    }

    public async ValueTask WaitAsync(int bytes,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        while(Paused)await Task.Delay(250,token).ConfigureAwait(false);
        int rate=RateMiB;
        if(rate==0)return;
        // Metadata has no known transfer length. Pace batches separately from payload reads.
        if(bytes==0)
        {
            await Task.Delay(Math.Clamp(256/rate,1,30),token).ConfigureAwait(false);
            return;
        }
        long due;
        lock(_sync)
        {
            long now=Stopwatch.GetTimestamp();
            due=Math.Max(now,_next);
            _next=due+(long)(bytes*(double)Stopwatch.Frequency/(rate*1048576d));
        }
        double wait=(due-Stopwatch.GetTimestamp())*1000d/Stopwatch.Frequency;
        if(wait>=Math.Min(15,Math.Max(1,bytes/1048576d*1000/rate)))await Task.Delay(TimeSpan.FromMilliseconds(wait),token).ConfigureAwait(false);
        while(Paused)await Task.Delay(250,token).ConfigureAwait(false);
    }
}
