using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using RomForge.Core;

internal static class PerformanceChecks
{
    private sealed record Measurement(string Name,int Iterations,long BytesPerIteration,double MedianMilliseconds,double MiBPerSecond,long MedianAllocatedBytes);
    public static async Task Run(string reportPath)
    {
        const int size=8*1024*1024;
        const int iterations=3;
        var raw=new byte[size];
        var random=new Random(42);
        random.NextBytes(raw);
        Array.Clear(raw,size/4,size/2);
        var packed=Lz4BlockEncoder.Encode(raw);
        using var encoded=new MemoryStream();
        SparseConverter.Encode(new MemoryStream(raw,false),encoded);
        byte[] sparse=encoded.ToArray();
        byte[] digest=SHA256.HashData(raw);
        var measurements=new List<Measurement>();
        void Verify(byte[] data)
        {
            if(!SHA256.HashData(data).AsSpan().SequenceEqual(digest))throw new Exception("Benchmark data mismatch.");
        }
        void Measure(string name,long bytes,Func<byte[]> work,Action<byte[]> validate)
        {
            validate(work()); // warmup and independent verification outside the timing
            var times=new double[iterations];
            var allocated=new long[iterations];
            for(int i=0;i<iterations;i++)
            {
                long before=GC.GetTotalAllocatedBytes(true);
                long started=Stopwatch.GetTimestamp();
                byte[] result=work();
                times[i]=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                allocated[i]=GC.GetTotalAllocatedBytes(true)-before;
                validate(result);
            }
            Array.Sort(times);Array.Sort(allocated);
            double ms=Math.Max(times[iterations/2],0.000001);
            measurements.Add(new(name,iterations,bytes,ms,bytes/(1024d*1024)/(ms/1000),allocated[iterations/2]));
        }
        Measure("lz4-encode",size,()=>Lz4BlockEncoder.Encode(raw),x=>Verify(Lz4BlockDecoder.Decode(x,size)));
        Measure("lz4-decode",size,()=>Lz4BlockDecoder.Decode(packed,size),Verify);
        Measure("sparse-encode",size,()=>{
            using var input=new MemoryStream(raw,false);
            using var output=new MemoryStream();
            SparseConverter.Encode(input,output);
            return output.ToArray();
        },x=>{
            using var input=new MemoryStream(x,false);
            using var output=new MemoryStream();
            SparseConverter.Expand(input,output,size);
            Verify(output.ToArray());
        });
        Measure("sparse-expand",size,()=>{
            using var input=new MemoryStream(sparse,false);
            using var output=new MemoryStream();
            SparseConverter.Expand(input,output,size);
            return output.ToArray();
        },Verify);
        byte[] crcExpected=BitConverter.GetBytes(Ext4Checksums.Update(uint.MaxValue,raw));
        Measure("ext4-crc32c",size,()=>BitConverter.GetBytes(Ext4Checksums.Update(uint.MaxValue,raw)),
            value=>{if(!value.SequenceEqual(crcExpected))throw new Exception("CRC32C benchmark mismatch.");});
        using var process=Process.GetCurrentProcess();
        process.Refresh();
        var report=new
        {
            schemaVersion=1, timestampUtc=DateTimeOffset.UtcNow,
            commit=Environment.GetEnvironmentVariable("GITHUB_SHA"),
            os=RuntimeInformation.OSDescription,architecture=RuntimeInformation.ProcessArchitecture.ToString(),
            runtime=RuntimeInformation.FrameworkDescription,processorCount=Environment.ProcessorCount,
            fixture="8 MiB deterministic random data with middle half zero; in-memory",
            peakWorkingSetBytes=process.PeakWorkingSet64,
            measurements
        };
        string path=Path.GetFullPath(reportPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            await JsonSerializer.SerializeAsync(file,report,new JsonSerializerOptions(JsonSerializerDefaults.Web){WriteIndented=true});
        foreach(var m in measurements)Console.WriteLine($"{m.Name}: {m.MiBPerSecond:F1} MiB/s, {m.MedianMilliseconds:F2} ms, {m.MedianAllocatedBytes:N0} allocated bytes");
        Console.WriteLine("Performance report: "+path);
    }
}
