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
        const int iterations=5;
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
        void Verify(ReadOnlyMemory<byte> data)
        {
            if(!SHA256.HashData(data.Span).AsSpan().SequenceEqual(digest))throw new Exception("Benchmark data mismatch.");
        }
        static ReadOnlyMemory<byte> Written(MemoryStream output)
            =>output.TryGetBuffer(out var buffer)?buffer.AsMemory(0,checked((int)output.Length)):
                throw new InvalidOperationException("Benchmark buffer unavailable.");
        void Measure(string name,long bytes,Func<ReadOnlyMemory<byte>> work,Action<ReadOnlyMemory<byte>> validate)
        {
            validate(work()); // warmup and independent verification outside the timing
            var times=new double[iterations];
            var allocated=new long[iterations];
            for(int i=0;i<iterations;i++)
            {
                long before=GC.GetTotalAllocatedBytes(true);
                long started=Stopwatch.GetTimestamp();
                ReadOnlyMemory<byte> result=work();
                times[i]=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                allocated[i]=GC.GetTotalAllocatedBytes(true)-before;
                validate(result);
            }
            Array.Sort(times);Array.Sort(allocated);
            double ms=Math.Max(times[iterations/2],0.000001);
            measurements.Add(new(name,iterations,bytes,ms,bytes/(1024d*1024)/(ms/1000),allocated[iterations/2]));
        }
        Measure("lz4-encode",size,()=>Lz4BlockEncoder.Encode(raw),x=>Verify(Lz4BlockDecoder.Decode(x.Span,size)));
        Measure("lz4-decode",size,()=>Lz4BlockDecoder.Decode(packed,size),Verify);
        Measure("sparse-encode",size,()=>{
            using var input=new MemoryStream(raw,false);
            using var output=new MemoryStream();
            SparseConverter.Encode(input,output);
            return Written(output);
        },x=>{
            using var input=new MemoryStream(x.ToArray(),false);
            using var output=new MemoryStream();
            SparseConverter.Expand(input,output,size);
            Verify(Written(output));
        });
        Measure("sparse-expand",size,()=>{
            using var input=new MemoryStream(sparse,false);
            using var output=new MemoryStream();
            SparseConverter.Expand(input,output,size);
            return Written(output);
        },Verify);
        byte[] crcExpected=BitConverter.GetBytes(Ext4Checksums.Update(uint.MaxValue,raw));
        Measure("ext4-crc32c",size,()=>BitConverter.GetBytes(Ext4Checksums.Update(uint.MaxValue,raw)),
            value=>{if(!value.Span.SequenceEqual(crcExpected))throw new Exception("CRC32C benchmark mismatch.");});
        Measure("sparse-virtual-read",size,()=>{
            using var input=new MemoryStream(sparse,false);
            using var view=SparseImageStream.Open(input,size);
            byte[] data=new byte[size];view.ReadExactly(data);return data;
        },Verify);
        byte[] payload=PayloadExtractionChecks.Fixture(0,raw,raw);
        Measure("payload-raw-extract",size,()=>{
            using var input=new MemoryStream(payload,false);
            using var output=new MemoryStream();
            PayloadReader.Extract(input,output,"system",size);
            return Written(output);
        },Verify);
        // A separate workload exposes the fast path for long runs of identical words.
        byte[] zeros=new byte[size];byte[] zeroDigest=SHA256.HashData(zeros);
        Measure("sparse-fill-encode",size,()=>{
            using var input=new MemoryStream(zeros,false);
            using var output=new MemoryStream();
            SparseConverter.Encode(input,output);
            return Written(output);
        },data=>{
            using var input=new MemoryStream(data.ToArray(),false);
            using var output=new MemoryStream();
            SparseConverter.Expand(input,output,size);
            if(!SHA256.HashData(Written(output).Span).SequenceEqual(zeroDigest))
                throw new Exception("Sparse fill benchmark mismatch.");
        });
        var fixtureDirectory=Directory.CreateTempSubdirectory("romforge-benchmark-");
        try
        {
            await ReferenceImageChecks.Generate(fixtureDirectory.FullName);
            byte[] expected=File.ReadAllBytes(Path.Combine(fixtureDirectory.FullName,"source","repeat"));
            foreach(string format in new[]{"ext4","ext4-checksums","erofs","erofs-lz4"})
            {
                string image=Path.Combine(fixtureDirectory.FullName,"native-"+format+".img");
                using var input=File.OpenRead(image);
                var reader=new VirtualImageReader(input);
                const int repetitions=64;
                Measure(format+"-cached-read",expected.Length*repetitions,()=>{
                    using var output=new MemoryStream(expected.Length*repetitions);
                    for(int i=0;i<repetitions;i++)
                        reader.CopyFile(reader.Find("/repeat")??throw new InvalidDataException("Missing benchmark file"),output,expected.Length);
                    return Written(output);
                },data=>{
                    if(data.Length!=expected.Length*repetitions)throw new Exception("Filesystem benchmark length mismatch.");
                    for(int i=0;i<repetitions;i++)
                        if(!data.Span.Slice(i*expected.Length,expected.Length).SequenceEqual(expected))
                            throw new Exception("Filesystem benchmark data mismatch.");
                });
            }
        }
        finally{fixtureDirectory.Delete(true);}
        using var process=Process.GetCurrentProcess();
        process.Refresh();
        var report=new
        {
            schemaVersion=3, timestampUtc=DateTimeOffset.UtcNow,
            commit=Environment.GetEnvironmentVariable("GITHUB_SHA"),
            os=RuntimeInformation.OSDescription,architecture=RuntimeInformation.ProcessArchitecture.ToString(),
            runtime=RuntimeInformation.FrameworkDescription,processorCount=Environment.ProcessorCount,
            fixture="8 MiB deterministic memory codec/payload inputs; filesystem reads use native synthetic on-disk fixtures and warm metadata caches. Peak working set is process-wide, not per case.",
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
