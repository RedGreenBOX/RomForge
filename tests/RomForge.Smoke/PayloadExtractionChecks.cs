using System.Buffers.Binary;
using System.Security.Cryptography;
using RomForge.Core;

internal static class PayloadExtractionChecks
{
    static byte[] V(ulong n)
    {var b=new List<byte>();while(n>=128){b.Add((byte)(n|128));n>>=7;}b.Add((byte)n);return b.ToArray();}
    static byte[] Join(params byte[][] parts)=>parts.SelectMany(x=>x).ToArray();
    static byte[] Num(int f,ulong n)=>Join(V((ulong)f*8),V(n));
    static byte[] Bytes(int f,byte[] data)=>Join(V((ulong)f*8+2),V((ulong)data.Length),data);
    static byte[] Fixture(ulong type,byte[] blob,byte[] raw,bool badHash=false,bool overlap=false,bool delta=false,bool duplicateBlock=false,bool duplicateType=false)
    {
        byte[] ext=Join(Num(1,0),Num(2,1));
        byte[] op=Join(Num(1,type),duplicateType?Num(1,type):[],Num(2,0),Num(3,(ulong)blob.Length),Bytes(6,ext),
            blob.Length==0?[]:Bytes(8,badHash?new byte[32]:SHA256.HashData(blob)));
        byte[] info=Join(Num(1,(ulong)raw.Length),Bytes(2,SHA256.HashData(raw)));
        byte[] part=Join(Bytes(1,"system"u8.ToArray()),Bytes(7,info),Bytes(8,op),overlap?Bytes(8,op):[]);
        byte[] man=Join(Num(3,4096),duplicateBlock?Num(3,4096):[],Num(12,delta?1ul:0ul),Bytes(13,part));
        byte[] h=new byte[24];"CrAU"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt64BigEndian(h.AsSpan(4),2);BinaryPrimitives.WriteUInt64BigEndian(h.AsSpan(12),(ulong)man.Length);
        return Join(h,man,blob);
    }
    static void Check(ulong type,byte[] blob,byte[] raw)
    {
        using var output=new MemoryStream();
        var result=PayloadReader.Extract(new MemoryStream(Fixture(type,blob,raw)),output,"system",4096);
        if(!output.ToArray().SequenceEqual(raw)||result.Bytes!=4096)throw new Exception("OTA output mismatch.");
    }
    static void Reject<T>(Action a) where T:Exception
    {try{a();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static void Run()
    {
        byte[] raw=Enumerable.Repeat((byte)0x53,4096).ToArray();
        byte[] bz=Convert.FromBase64String("QlpoOTFBWSZTWZYBP88AAApCAIAECAAACCAAMMwFU2piCgPF3JFOFCQlgE/zwA==");
        byte[] xz=Convert.FromBase64String("/Td6WFoAAAFpIt42AgAhARYAAAB0L+Wj4A//ABldACnv+7/+o7Fe5fg/sqomVfhocEFwFQ4kGM8AAAAAVo37AgABMYAgAAAAeR+nHT4wDYsCAAAAAAFZWg==");
        Check(0,raw,raw);Check(1,bz,raw);Check(8,xz,raw);Check(6,[],new byte[4096]);
        Reject<InvalidDataException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(0,raw,raw,true)),new MemoryStream(),"system",4096));
        Reject<InvalidDataException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(0,raw,raw,overlap:true)),new MemoryStream(),"system",4096));
        Reject<InvalidDataException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(0,raw,raw)),new MemoryStream(),"system",4095));
        Reject<NotSupportedException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(4,raw,raw)),new MemoryStream(),"system",4096));
        Reject<NotSupportedException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(0,raw,raw,delta:true)),new MemoryStream(),"system",4096));
        Reject<InvalidDataException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(0,raw,new byte[4096])),new MemoryStream(),"system",4096));
        Reject<OperationCanceledException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(0,raw,raw)),new MemoryStream(),"system",4096,new CancellationToken(true)));
        Reject<InvalidDataException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(0,raw,raw,duplicateBlock:true)),new MemoryStream(),"system",4096));
        Reject<InvalidDataException>(()=>PayloadReader.Extract(new MemoryStream(Fixture(0,raw,raw,duplicateType:true)),new MemoryStream(),"system",4096));
        Reject<OperationCanceledException>(()=>PayloadReader.Read(new MemoryStream(Fixture(0,raw,raw)),token:new CancellationToken(true)));
        Console.WriteLine("14 payload extraction checks passed");
    }
}
