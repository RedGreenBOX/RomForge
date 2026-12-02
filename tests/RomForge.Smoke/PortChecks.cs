using System.Text;
using System.Security.Cryptography;
using RomForge.Core;
internal static class PortChecks
{
    static void Assert(bool ok){if(!ok)throw new Exception("Port analysis assertion failed.");}
    static void Reject<T>(Action a)where T:Exception{try{a();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static async Task Run()
    {
        var props=BuildPropertyReader.Read(new StringReader("# comment\nro.product.device=onyx\nro.product.device=other\nimport /vendor/default.prop\na=b=c\n"));
        Assert(props.Get("ro.product.device")==null&&props.Conflicts.Count==1&&props.UnresolvedDirectives.Count==1);
        Assert(props.Get("a")=="b=c");
        Reject<InvalidDataException>(()=>BuildPropertyReader.Read(new StringReader("bad key=value")));
        var kernel=KernelConfigReader.Read(new StringReader("CONFIG_EROFS_FS=y\n# CONFIG_EXT4_FS is not set\nCONFIG_F2FS_FS=m\nCONFIG_X=y\nCONFIG_X=n\n"));
        Assert(kernel.State("CONFIG_EROFS_FS")=="built-in"&&kernel.State("CONFIG_EXT4_FS")=="disabled");
        Assert(kernel.State("CONFIG_F2FS_FS")=="module"&&kernel.State("CONFIG_X")=="unknown"&&kernel.State("CONFIG_MISSING")=="unknown");
        const string json="{\"schemaVersion\":1,\"codename\":\"onyx\",\"soc\":\"SM8735\",\"abi\":\"arm64-v8a\",\"base\":{\"android\":17},\"donor\":{\"android\":17},\"stock\":{\"major\":4,\"required\":true},\"reviewRequired\":true,\"flashEnabled\":false}";
        var profile=PortProfile.Read(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        Assert(profile.Codename=="onyx"&&profile.StockMajor==4);
        Reject<InvalidDataException>(()=>PortProfile.Read(new MemoryStream(Encoding.UTF8.GetBytes(json.Replace("\"flashEnabled\":false","\"flashEnabled\":true")))));
        var root=Directory.CreateTempSubdirectory("romforge-port-");
        string Dir(string role)=>Directory.CreateDirectory(Path.Combine(root.FullName,role)).FullName;
        string b=Dir("base"),d=Dir("donor"),s=Dir("stock");
        void Prop(string dir,string device,string extra="")=>File.WriteAllText(Path.Combine(dir,"build.prop"),$"ro.product.device={device}\nro.product.cpu.abi=arm64-v8a\nro.build.version.release=17\n"+extra);
        void Img(string dir,string name)=>File.WriteAllBytes(Path.Combine(dir,name+".img"),"ANDROID!"u8.ToArray());
        try
        {
            Prop(b,"onyx");Prop(d,"donor");Prop(s,"onyx","ro.mi.os.version.name=OS4.0\n");
            Img(b,"boot");Img(b,"vendor");Img(b,"system");Img(d,"system");Img(d,"boot");Img(d,"my_product");Img(d,"persist");Img(d,"modem");Img(s,"modem");
            byte[] large=new byte[1024*1024+17];
            new Random(42).NextBytes(large);
            File.WriteAllBytes(Path.Combine(d,"large.img"),large);
            var plan=await PortPlanner.AnalyzeAsync(profile,b,d,s);
            Assert(plan.Sources[1].Images.Single(x=>x.Name=="large").Sha256==Convert.ToHexStringLower(SHA256.HashData(large)));
            Assert(plan.Sources[0].Images.Single(x=>x.Name=="boot").Sha256==Convert.ToHexStringLower(SHA256.HashData("ANDROID!"u8)));
            try{await PortPlanner.AnalyzeAsync(profile,b,d,s,new CancellationToken(true));throw new Exception("Cancellation ignored.");}catch(OperationCanceledException){}
            Assert(plan.Status=="ANALYSIS_ONLY"&&!plan.FlashEnabled);
            Assert(plan.Candidates.Single(x=>x.Partition=="boot").Role=="base"&&plan.Candidates.Single(x=>x.Partition=="system").Role=="donor");
            Assert(plan.Candidates.Single(x=>x.Partition=="persist").Status=="blocked"&&plan.Candidates.Single(x=>x.Partition=="modem").Role=="stock");
            Assert(plan.Candidates.Single(x=>x.Partition=="my_product").Role=="donor"&&plan.Sources[0].Images.All(x=>x.Sha256.Length==64));
            Assert(plan.Issues.Any(x=>x.Code=="rollback")&&!plan.Issues.Any(x=>x.Code=="stock-version"));
            string payload=Path.Combine(root.FullName,"test-payload.bin");
            byte[] raw=Enumerable.Repeat((byte)0x53,4096).ToArray();
            File.WriteAllBytes(payload,PayloadExtractionChecks.Fixture(0,raw,raw));
            string prepared=Path.Combine(root.FullName,"prepared");
            await ProjectSourceImporter.ImportAsync(payload,prepared,"donor",1024*1024);
            Assert(File.ReadAllBytes(Path.Combine(prepared,"system.img")).SequenceEqual(raw));
            try{await ProjectSourceImporter.ImportAsync(payload,Path.Combine(root.FullName,"too-small"),"donor",16);throw new Exception("Budget ignored.");}catch(InvalidDataException){}
            Assert(!Directory.Exists(Path.Combine(root.FullName,"too-small")));
            string superFile=Path.Combine(root.FullName,"super.img");
            byte[] superBytes=SuperMetadataChecks.CreateImage();
            Array.Fill(superBytes,(byte)0x62,40*512,4096);
            File.WriteAllBytes(superFile,superBytes);
            string superPrepared=Path.Combine(root.FullName,"super-prepared");
            await ProjectSourceImporter.ImportAsync(superFile,superPrepared,"donor",1024*1024);
            Assert(File.ReadAllBytes(Path.Combine(superPrepared,"system.img")).SequenceEqual(Enumerable.Repeat((byte)0x62,4096)));
            // A non-Xiaomi device and arbitrary donor do not need a predefined profile or adapter.
            Prop(b,"generic_phone");Prop(d,"other_donor");Prop(s,"generic_phone");
            var auto=await PortPlanner.AnalyzeAutoAsync(b,d,s);
            Assert(auto.Profile.Codename=="generic_phone"&&auto.Profile.StockMajor==0&&auto.Profile.StockAndroid==17);
            Assert(!auto.Issues.Any(x=>x.Code is "stock-version" or "property-mismatch")&&!auto.FlashEnabled);
            File.WriteAllText(Path.Combine(b,"build.prop"),"ro.product.system.device=generic_phone\nro.system.product.cpu.abi=arm64-v8a\nro.system.build.version.release=12L\n");
            auto=await PortPlanner.AnalyzeAutoAsync(b,d,s);
            Assert(auto.Profile.Codename=="generic_phone"&&auto.Profile.BaseAndroid==12&&!auto.Issues.Any(x=>x.Code=="property-mismatch"));
            var ambiguous=BuildPropertyReader.Read(new StringReader("ro.product.system.device=one\nro.product.vendor.device=two\n"));
            Assert(AndroidSourceIdentity.Value(ambiguous,"ro.product.device")==null);
            Prop(b,"generic_phone");
            Prop(s,"wrong");
            auto=await PortPlanner.AnalyzeAutoAsync(b,d,s);
            Assert(auto.Issues.Any(x=>x.Code=="property-mismatch"));
            Prop(b,"onyx");Prop(d,"donor");
            Prop(s,"wrong","ro.mi.os.version.name=OS3.0\n");File.Delete(Path.Combine(s,"modem.img"));
            plan=await PortPlanner.AnalyzeAsync(profile,b,d,s);
            Assert(plan.Issues.Any(x=>x.Code=="property-mismatch")&&plan.Issues.Any(x=>x.Code=="stock-version"));
            Assert(plan.Candidates.Single(x=>x.Partition=="modem").Status=="missing");
            try{await PortPlanner.AnalyzeAsync(profile,b,b,s);throw new Exception("Duplicate source accepted.");}catch(ArgumentException){}
            using(var oversized=File.Create(Path.Combine(b,"build.prop")))oversized.SetLength(16L*1024*1024+1);
            try{await PortPlanner.AnalyzeAsync(profile,b,d,s);throw new Exception("Oversized build.prop accepted.");}catch(InvalidDataException){}
        }
        finally{root.Delete(true);}
        Console.WriteLine("28 port analysis checks passed");
    }
}
