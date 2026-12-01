using System.Buffers.Binary;
using System.Text;
using RomForge.Core;

internal static class MalformedInputChecks
{
    static void Check(bool ok){if(!ok)throw new Exception("Malformed input assertion failed.");}
    static void Reject<T>(Action action)where T:Exception
    {try{action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    static void W16(byte[] b,int at,ushort v)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at),v);
    static void W32(byte[] b,int at,uint v)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at),v);
    static void W64(byte[] b,int at,ulong v)=>BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at),v);
    static byte[] Elf()
    {
        byte[] b=new byte[512];
        b[0]=127;b[1]=69;b[2]=76;b[3]=70;b[4]=2;b[5]=1;b[6]=1;
        W16(b,16,3);W16(b,18,183);W64(b,32,64);W16(b,54,56);W16(b,56,2);
        W32(b,64,1);W64(b,80,0x1000);W64(b,96,512);
        W32(b,120,2);W64(b,128,192);W64(b,152,96);
        W64(b,192,5);W64(b,200,0x1140);
        W64(b,208,10);W64(b,216,32);
        W64(b,224,1);W64(b,232,1);
        W64(b,240,1);W64(b,248,1);
        Encoding.ASCII.GetBytes("\0libc.so\0").CopyTo(b,320);
        return b;
    }
    static byte[] Symbols()
    {
        byte[] b=new byte[512];
        b[0]=127;b[1]=69;b[2]=76;b[3]=70;b[4]=2;b[5]=1;b[6]=1;
        W16(b,16,3);W64(b,40,64);W16(b,58,64);W16(b,60,3);
        // Section 1 string table, section 2 dynamic symbols.
        W32(b,128+4,3);W64(b,128+24,320);W64(b,128+32,32);
        W32(b,192+4,11);W64(b,192+24,384);W64(b,192+32,48);W32(b,192+40,1);W64(b,192+56,24);
        Encoding.ASCII.GetBytes("\0needed\0").CopyTo(b,320);
        W32(b,384,1);b[388]=0x10;
        W32(b,408,1);b[412]=0x10;
        return b;
    }
    public static void Run()
    {
        var elf=Elf();
        Check(ElfInspector.Read(new MemoryStream(elf)).Needed.SequenceEqual(new[]{"libc.so","libc.so"}));
        Reject<InvalidDataException>(()=>ElfInspector.Read(new MemoryStream(elf[..52])));
        W64(elf,240,5);W64(elf,248,0x1150);
        Reject<InvalidDataException>(()=>ElfInspector.Read(new MemoryStream(elf)));
        elf=Elf();elf[321]=0xff;
        Reject<InvalidDataException>(()=>ElfInspector.Read(new MemoryStream(elf)));
        elf=Elf();Array.Fill(elf,(byte)'a',321,31);
        Reject<InvalidDataException>(()=>ElfInspector.Read(new MemoryStream(elf)));
        var symbols=Symbols();
        Check(ElfSymbolReader.Read(new MemoryStream(symbols)).Required.SequenceEqual(new[]{"needed"}));
        Reject<OperationCanceledException>(()=>ElfSymbolReader.Read(new MemoryStream(symbols),new CancellationToken(true)));
        Reject<InvalidDataException>(()=>ElfSymbolReader.Read(new MemoryStream(symbols[..63])));
        symbols[6]=0;
        Reject<NotSupportedException>(()=>ElfSymbolReader.Read(new MemoryStream(symbols)));
        symbols=Symbols();symbols[321]=0xff;
        Reject<InvalidDataException>(()=>ElfSymbolReader.Read(new MemoryStream(symbols)));
        symbols=Symbols();Array.Fill(symbols,(byte)'a',321,31);
        Reject<InvalidDataException>(()=>ElfSymbolReader.Read(new MemoryStream(symbols)));
        var module=Elf();W16(module,16,1);
        Reject<OperationCanceledException>(()=>KernelModuleInspector.Read(new MemoryStream(module),new CancellationToken(true)));
        Reject<InvalidDataException>(()=>KernelModuleInspector.Read(new MemoryStream(module[..63])));
        var entry=new CpioEntry("init",1,0x81ed,0,0,1,0,0,0,0,0,true,[1,2,3]);
        byte[] archive=CpioArchive.Write([entry],4096);
        Check(CpioArchive.Read(archive).Single().Data.SequenceEqual(entry.Data));
        var invalid=(byte[])archive.Clone();invalid[6]=(byte)'g';
        Reject<InvalidDataException>(()=>CpioArchive.Read(invalid));
        invalid=(byte[])archive.Clone();invalid[6]=0xff;
        Reject<InvalidDataException>(()=>CpioArchive.Read(invalid));
        invalid=(byte[])archive.Clone();invalid[116]^=1;
        Reject<InvalidDataException>(()=>CpioArchive.Read(invalid));
        Reject<OperationCanceledException>(()=>CpioArchive.Read(archive,new CancellationToken(true)));
        Console.WriteLine("Malformed ELF, module, CPIO, duplicate fields and cancellation verified.");
    }
}
