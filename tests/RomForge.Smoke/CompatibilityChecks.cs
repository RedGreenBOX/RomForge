using System.Text;
using System.Buffers.Binary;
using RomForge.Core;
internal static class CompatibilityChecks
{
    static void Assert(bool value){if(!value)throw new Exception("Compatibility assertion failed.");}
    static void Reject<T>(Action action) where T:Exception{try{action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    static VintfDocument V(string s)=>VintfInventory.Read(new MemoryStream(Encoding.UTF8.GetBytes(s)));
    static void W16(byte[] b,int p,ushort x)=>BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(p),x);
    static void W32(byte[] b,int p,uint x)=>BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(p),x);
    static void W64(byte[] b,int p,ulong x)=>BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(p),x);
    public static void Run()
    {
        var a=V("<manifest type='device' target-level='8'><hal format='aidl'><name>android.hardware.foo</name><version>1</version><fqname>IFoo/default</fqname></hal></manifest>");
        Assert(a.TargetLevel=="8"&&a.Hals.Single().Instances.Single()=="IFoo/default");
        var m=V("<compatibility-matrix><hal format='aidl'><name>android.hardware.foo</name></hal><hal><name>android.hardware.bar</name></hal></compatibility-matrix>");
        Assert(VintfInventory.MissingNames(m,[a]).SequenceEqual(new[]{"hidl:android.hardware.bar"}));
        Reject<System.Xml.XmlException>(()=>V("<!DOCTYPE manifest [<!ENTITY e SYSTEM 'file:///etc/passwd'>]><manifest>&e;</manifest>"));
        Reject<InvalidDataException>(()=>V("<invalid/>"));
        var contexts=FileContextsReader.Read(new StringReader("# comment\n/system/bin/foo -- u:object_r:system_file:s0\n/system/a\\ b u:object_r:system_file:s0\n/system/tmp <<none>>\n"));
        Assert(contexts.Count==3&&contexts[0].FileType=="--"&&contexts[1].Pattern=="/system/a\\ b");
        Assert(contexts[2].Context=="<<none>>");
        Reject<InvalidDataException>(()=>FileContextsReader.Read(new StringReader("/x -q u:object_r:x:s0")));
        byte[] elf=new byte[512];elf[0]=0x7f;elf[1]=69;elf[2]=76;elf[3]=70;elf[4]=2;elf[5]=1;elf[6]=1;
        W16(elf,18,183);W64(elf,32,64);W16(elf,54,56);W16(elf,56,2);
        W32(elf,64,1);W64(elf,80,0x1000);W64(elf,96,512);
        W32(elf,120,2);W64(elf,128,192);W64(elf,152,80);
        W64(elf,192,5);W64(elf,200,0x1140);
        W64(elf,208,10);W64(elf,216,32);
        W64(elf,224,1);W64(elf,232,1);
        W64(elf,240,14);W64(elf,248,9);
        Encoding.ASCII.GetBytes("\0libc.so\0libfoo.so\0").CopyTo(elf,320);
        var e=ElfInspector.Read(new MemoryStream(elf));
        Assert(e.Bits==64&&e.Machine==183&&e.Soname=="libfoo.so"&&e.Needed.SequenceEqual(new[]{"libc.so"}));
        W64(elf,232,32);Reject<InvalidDataException>(()=>ElfInspector.Read(new MemoryStream(elf)));
        Console.WriteLine("9 compatibility checks passed");
    }
}
