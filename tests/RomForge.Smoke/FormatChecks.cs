using System.Buffers.Binary;
using System.Security.Cryptography;
using RomForge.Core;

internal static class FormatChecks
{
    public static void Run()
    {
        static void Assert(bool value) { if(!value) throw new Exception("Format assertion failed."); }
        static void Reject(Action action) { try { action(); } catch(InvalidDataException) { return; } throw new Exception("Invalid format accepted."); }
        using var sparse=new MemoryStream();
        using(var w=new BinaryWriter(sparse,System.Text.Encoding.UTF8,true))
        {
            w.Write(0xed26ff3au); w.Write((ushort)1);w.Write((ushort)0);w.Write((ushort)28);w.Write((ushort)12);
            w.Write(4u);w.Write(3u);w.Write(3u);w.Write(0u);
            w.Write((ushort)0xcac1);w.Write((ushort)0);w.Write(1u);w.Write(16u);w.Write(new byte[]{1,2,3,4});
            w.Write((ushort)0xcac2);w.Write((ushort)0);w.Write(1u);w.Write(16u);w.Write(new byte[]{5,6,7,8});
            w.Write((ushort)0xcac3);w.Write((ushort)0);w.Write(1u);w.Write(12u);
        }
        sparse.Position=0;using var raw=new MemoryStream();
        var expanded=SparseConverter.Expand(sparse,raw,12);
        Assert(expanded.BytesWritten==12 && raw.ToArray().SequenceEqual(new byte[]{1,2,3,4,5,6,7,8,0,0,0,0}));
        sparse.Position=0;Reject(()=>SparseConverter.Expand(sparse,new MemoryStream(),11));
        using var canceledInput=new MemoryStream(sparse.ToArray());using var canceledOutput=new MemoryStream();
        try { SparseConverter.Expand(canceledInput,canceledOutput,12,new CancellationToken(true)); throw new Exception("Cancellation ignored."); }
        catch(OperationCanceledException) { Assert(canceledInput.Position==0&&canceledOutput.Length==0); }
        var corrupt=sparse.ToArray();corrupt[24]=1;Reject(()=>SparseConverter.Expand(new MemoryStream(corrupt),new MemoryStream(),12));
        byte[] manifest=[0x6a,0x08,0x0a,0x06,115,121,115,116,101,109];
        byte[] payload=new byte[24+manifest.Length];"CrAU"u8.CopyTo(payload);
        BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(4),2);BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(12),(ulong)manifest.Length);
        manifest.CopyTo(payload,24);
        var info=PayloadReader.Read(new MemoryStream(payload));
        Assert(info.Partitions.SequenceEqual(new[]{"system"}) && info.DataOffset==payload.Length && info.MinorVersion==0);
        Reject(()=>PayloadReader.Read(new MemoryStream(payload[..^1])));
        var super=new byte[16384];var geo=super.AsSpan(4096,52);
        BinaryPrimitives.WriteUInt32LittleEndian(geo,0x616c4467);BinaryPrimitives.WriteUInt32LittleEndian(geo[4..],52);
        BinaryPrimitives.WriteUInt32LittleEndian(geo[40..],1024);BinaryPrimitives.WriteUInt32LittleEndian(geo[44..],2);BinaryPrimitives.WriteUInt32LittleEndian(geo[48..],4096);
        SHA256.HashData(geo).CopyTo(geo[8..]);geo.CopyTo(super.AsSpan(8192,52));
        Assert(SuperGeometryReader.Read(new MemoryStream(super)).MetadataSlotCount==2);
        super[4096]=0;Assert(SuperGeometryReader.Read(new MemoryStream(super)).BackupUsed);
        super[8192]=0;Reject(()=>SuperGeometryReader.Read(new MemoryStream(super)));
        var fs=FsConfig.Read(new StringReader("system/bin/tool 0 2000 0755 capabilities=0x0\n"));
        Assert(fs["system/bin/tool"].Gid==2000);
        var diff=FsConfig.Compare(fs,new[]{"system/bin/new"});
        Assert(diff.MissingMetadata.SequenceEqual(new[]{"system/bin/new"})&&diff.RemovedPaths.SequenceEqual(new[]{"system/bin/tool"}));
        Reject(()=>FsConfig.Read(new StringReader("../escape 0 0 0755")));
        Reject(()=>FsConfig.Read(new StringReader("a 0 0 0755\na 0 0 0755")));
        var overflow=new byte[16384];var huge=overflow.AsSpan(4096,52);
        BinaryPrimitives.WriteUInt32LittleEndian(huge,0x616c4467);BinaryPrimitives.WriteUInt32LittleEndian(huge[4..],52);
        BinaryPrimitives.WriteUInt32LittleEndian(huge[40..],0xfffffe00);BinaryPrimitives.WriteUInt32LittleEndian(huge[44..],uint.MaxValue);BinaryPrimitives.WriteUInt32LittleEndian(huge[48..],4096);
        SHA256.HashData(huge).CopyTo(huge[8..]);Reject(()=>SuperGeometryReader.Read(new MemoryStream(overflow)));
        Assert(expanded.Crc32==0x88299e9u); // independent fixture CRC replaced below
        Console.WriteLine("14 format checks passed");
    }
}
