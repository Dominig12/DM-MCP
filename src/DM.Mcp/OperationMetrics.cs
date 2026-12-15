using System.Collections.Concurrent;
using System.Diagnostics;

internal sealed record ProcessSample(int pid,long workingSetBytes,long? privateBytes,long? peakWorkingSetBytes,double? cpuMilliseconds);

internal static class ProcessTelemetry
{
    private static T? Optional<T>(Func<T> read) where T:struct
    {
        try{return read();}
        catch(Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException){return null;}
    }
    internal static ProcessSample? Sample(Process process)
    {
        try
        {
            process.Refresh();
            if(process.HasExited)return null;
            return new(process.Id,process.WorkingSet64,Optional(() => process.PrivateMemorySize64),
                Optional(() => process.PeakWorkingSet64),Optional(() => process.TotalProcessorTime.TotalMilliseconds));
        }
        catch(Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {return null;}
    }
}

internal sealed class OperationMetrics
{
    private sealed class Counter
    {
        internal long Completed;
        internal long Faulted;
        internal long InFlight;
        internal double TotalMs;
        internal double MaxMs;
        internal double LastMs;
    }
    private readonly ConcurrentDictionary<string,Counter> counters=new(StringComparer.Ordinal);

    internal async Task<T> Track<T>(string operation,Func<Task<T>> action)
    {
        var counter=counters.GetOrAdd(operation,_=>new Counter());
        lock(counter)counter.InFlight++;
        var start=Stopwatch.GetTimestamp();
        bool faulted=false;
        try{return await action();}
        catch{faulted=true;throw;}
        finally
        {
            var elapsed=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            lock(counter)
            {
                counter.InFlight--;
                counter.Completed++;
                if(faulted)counter.Faulted++;
                counter.TotalMs+=elapsed;
                counter.MaxMs=Math.Max(counter.MaxMs,elapsed);
                counter.LastMs=elapsed;
            }
        }
    }

    internal object Snapshot()
    {
        return counters.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>
        {
            lock(p.Value)
            {
                var c=p.Value;
                return new {operation=p.Key,completed=c.Completed,faulted=c.Faulted,inFlight=c.InFlight,
                    totalMs=Math.Round(c.TotalMs,3),maxMs=Math.Round(c.MaxMs,3),lastMs=Math.Round(c.LastMs,3),
                    meanMs=c.Completed==0?0:Math.Round(c.TotalMs/c.Completed,3)};
            }
        }).ToArray();
    }
}
