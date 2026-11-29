using FileSystemInfo = RomForge.Core.FileSystemInfo;
using RomForge.Core;
internal static class FstabChecks
{
    static void Assert(bool ok){if(!ok)throw new Exception("Fstab assertion failed.");}
    static void Reject(string value)
    {try{FstabReader.Read(new StringReader(value));}catch(InvalidDataException){return;}throw new Exception("Invalid Fstab accepted.");}
    public static void Run()
    {
        const string text="# test\nsystem /system erofs ro logical,slotselect,first_stage_mount,avb=vbmeta_system\nsystem /system ext4 ro logical # alternate\nvendor /vendor ext4 ro wait\n";
        var entries=FstabReader.Read(new StringReader(text));
        Assert(entries.Count==3);
        Assert(entries[0].Logical&&entries[0].SlotSelect&&entries[0].FirstStage&&entries[0].Verified);
        Assert(!entries[2].Logical&&!entries[2].Verified);
        var erofs=new FileSystemInfo("EROFS",4096,1,4096,1,"","",0,0,null,0,0,null,0);
        var images=new Dictionary<string,FileSystemInfo>{{"/system",erofs},{"/vendor",erofs},{"/product",erofs}};
        var diff=FstabReader.Compare(entries,images);
        Assert(diff.Count==2&&diff.Any(x=>x.MountPoint=="/vendor"&&x.Severity=="mismatch"));
        Assert(diff.Any(x=>x.MountPoint=="/product"&&x.Severity=="unmapped"));
        Reject("system /system erofs ro");
        Reject("system /system erofs ro, logical");
        Console.WriteLine("7 Fstab checks passed");
    }
}
