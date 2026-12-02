using System.Buffers.Binary;
using System.Security.Cryptography;
using RomForge.Core;
internal static class PatchCodecChecks
{
    static void Check(bool ok){if(!ok)throw new Exception("Patch/codec assertion failed.");}
    static void Reject<T>(Action a)where T:Exception{try{a();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    static string Hash(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
    static void W16(byte[] b,int p,ushort v)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p),v);
    static void W32(byte[] b,int p,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p),v);
    public static void Run()
    {
        Check(Lz4BlockDecoder.Decode([0x30,97,98,99],3).SequenceEqual("abc"u8.ToArray()));
        Check(Lz4BlockDecoder.Decode([0x14,97,1,0,0x50,98,99,100,101,102],14).SequenceEqual("aaaaaaaaabcdef"u8.ToArray()));
        Check(Lz4BlockDecoder.Decode([0],0).Length==0);
        Reject<OperationCanceledException>(()=>Lz4BlockDecoder.Decode([0],0,token:new CancellationToken(true)));
        // Non-power-of-two offsets exercise overlapping repeat expansion.
        foreach(int distance in new[]{2,3,7,17,257})
        {
            byte[] repeated=new byte[65539];
            for(int i=0;i<repeated.Length;i++)repeated[i]=(byte)(i%distance);
            Check(Lz4BlockDecoder.Decode(Lz4BlockEncoder.Encode(repeated),repeated.Length).SequenceEqual(repeated));
        }
        byte[] literal=[0xf0,5,..Enumerable.Repeat((byte)1,20)];
        Check(Lz4BlockDecoder.Decode(literal,20).All(x=>x==1));
        Reject<InvalidDataException>(()=>Lz4BlockDecoder.Decode([0x10,97,0,0],8));
        Reject<InvalidDataException>(()=>Lz4BlockDecoder.Decode([0xf0,255],512));
        Reject<InvalidDataException>(()=>Lz4BlockDecoder.Decode([0x30,97],3));
        Reject<InvalidDataException>(()=>Lz4BlockDecoder.Decode([0x30,97,98,99],2));
        Reject<InvalidDataException>(()=>Lz4BlockDecoder.Decode([0],1024,100));
        Reject<OperationCanceledException>(()=>Lz4BlockEncoder.Encode([],new CancellationToken(true)));
        var rng=new Random(1729);
        foreach(int size in new[]{0,1,11,12,15,4096,16384,65536})
        {
            byte[] random=new byte[size];rng.NextBytes(random);
            Check(Lz4BlockDecoder.Decode(Lz4BlockEncoder.Encode(random),size).SequenceEqual(random));
            Array.Fill(random,(byte)0x41);
            Check(Lz4BlockDecoder.Decode(Lz4BlockEncoder.Encode(random),size).SequenceEqual(random));
        }
        // Mismatches around the chunked prefix-comparison boundaries.
        foreach(int offset in new[]{4095,4096,4097,8191,8192,8193})
        {
            byte[] pattern=new byte[32768];Array.Fill(pattern,(byte)0x41);pattern[offset]=0x42;
            byte[] packed=Lz4BlockEncoder.Encode(pattern);
            Check(Lz4BlockDecoder.Decode(packed,pattern.Length).SequenceEqual(pattern));
            Check(packed.SequenceEqual(Lz4BlockEncoder.Encode(pattern)));
        }
        byte[] longLiteral=new byte[1024*1024+15];rng.NextBytes(longLiteral);
        Check(Lz4BlockDecoder.Decode(Lz4BlockEncoder.Encode(longLiteral),longLiteral.Length).SequenceEqual(longLiteral));
        byte[] multiFrame=new byte[8*1024*1024+4097];
        Array.Fill(multiFrame,(byte)0x51);multiFrame[^1]=0x52;
        using(var frame=new MemoryStream())
        {
            Lz4LegacyFrame.Encode(multiFrame,frame);
            byte[] encoded=frame.ToArray();
            Check(Lz4LegacyFrame.Decode(encoded,multiFrame.Length).SequenceEqual(multiFrame));
            Reject<InvalidDataException>(()=>Lz4LegacyFrame.Decode(encoded,multiFrame.Length-1));
        }
        using var canceledFrame=new MemoryStream();
        Reject<OperationCanceledException>(()=>Lz4LegacyFrame.Encode([1],canceledFrame,new CancellationToken(true)));
        Check(canceledFrame.Length==0);
        var root=Directory.CreateTempSubdirectory("romforge-patch-");
        string P(string n)=>Path.Combine(root.FullName,n);
        byte[] a="abcdef"u8.ToArray(),b="aXYdef"u8.ToArray();
        try
        {
            File.WriteAllBytes(P("source"),a);
            var result=FilePatchEngine.Apply(P("source"),P("out"),Hash(a),Hash(b),[new(1,"6263","5859")],100);
            Check(result.PatchCount==1&&File.ReadAllBytes(P("out")).SequenceEqual(b)&&File.ReadAllBytes(P("source")).SequenceEqual(a));
            Reject<IOException>(()=>FilePatchEngine.Apply(P("source"),P("out"),Hash(a),Hash(b),[new(1,"6263","5859")],100));
            Reject<InvalidDataException>(()=>FilePatchEngine.Apply(P("source"),P("bad"),Hash(a),Hash(a),[new(1,"6263","5859")],100));
            Reject<InvalidDataException>(()=>FilePatchEngine.Apply(P("source"),P("bad"),Hash(a),Hash(b),[new(1,"0000","5859")],100));
            Reject<InvalidDataException>(()=>FilePatchEngine.Apply(P("source"),P("bad"),Hash(a),Hash(b),[new(1,"6263","5859"),new(2,"63","59")],100));
            Reject<OperationCanceledException>(()=>FilePatchEngine.Apply(P("source"),P("bad"),Hash(a),Hash(b),[new(1,"6263","5859")],100,new CancellationToken(true)));
            Check(!File.Exists(P("bad"))&&!root.EnumerateFiles("*.partial").Any());
            var big=new byte[2*1024*1024+9];new Random(43).NextBytes(big);
            var changed=(byte[])big.Clone();Array.Fill(changed,(byte)0x77,3,1024*1024);
            File.WriteAllBytes(P("large"),big);
            var largePatch=new BytePatch(3,Convert.ToHexString(big.AsSpan(3,1024*1024)),Convert.ToHexString(changed.AsSpan(3,1024*1024)));
            var bigResult=FilePatchEngine.Apply(P("large"),P("large-out"),Hash(big),Hash(changed),[largePatch],big.Length);
            Check(bigResult.AfterSha256.Equals(Hash(changed),StringComparison.OrdinalIgnoreCase)&&File.ReadAllBytes(P("large-out")).SequenceEqual(changed));
        }
        finally{root.Delete(true);}
        byte[] ext=new byte[16*1024];W16(ext,1080,0xef53);W32(ext,1024,16);W32(ext,1028,16);W32(ext,1044,1);W32(ext,1056,16);W32(ext,1064,16);W32(ext,2056,3);
        int inode=3072+128;W16(ext,inode,0x81a4);W32(ext,inode+104,8);
        int block=8192;W32(ext,block,0xea020000);W32(ext,block+4,1);W32(ext,block+8,1);
        int entry=block+32;ext[entry]=7;ext[entry+1]=6;W16(ext,entry+2,1000);W32(ext,entry+8,4);
        "selinux"u8.CopyTo(ext.AsSpan(entry+16));"test"u8.CopyTo(ext.AsSpan(block+1000));
        var fs=new Ext4Reader(new MemoryStream(ext));
        Check(fs.ReadAllXattrs(2).Single().ValueBase64=="dGVzdA==");
        W16(ext,entry+2,32);Reject<InvalidDataException>(()=>fs.ReadAllXattrs(2));
        // Bound fallback output and exercise maximum supported input.
        byte[] maximum=new byte[8*1024*1024];
        new Random(792).NextBytes(maximum);
        byte[] maximumPacked=Lz4BlockEncoder.Encode(maximum);
        Check(maximumPacked.Length<=1+maximum.Length+(maximum.Length-15)/255+1);
        Check(Lz4BlockDecoder.Decode(maximumPacked,maximum.Length).SequenceEqual(maximum));
        Check(maximumPacked.SequenceEqual(Lz4BlockEncoder.Encode(maximum)));
        Reject<InvalidDataException>(()=>Lz4BlockDecoder.Decode([0],1));
        Console.WriteLine("63 patch, codec and external xattr checks passed");
    }
}
