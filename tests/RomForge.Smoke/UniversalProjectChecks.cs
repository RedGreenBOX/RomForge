using System.Buffers.Binary;
using System.Security.Cryptography;
using RomForge.Core;

internal static class UniversalProjectChecks
{
    private static void Check(bool ok,string message)
    {if(!ok)throw new Exception(message);}
    private static async Task Reject(Func<Task> action)
    {
        try{await action();}
        catch(InvalidDataException){return;}
        throw new Exception("Invalid project was accepted.");
    }
    public static async Task Run()
    {
        var root=Directory.CreateTempSubdirectory("romforge-universal-");
        try
        {
            string Dir(string role)=>Directory.CreateDirectory(Path.Combine(root.FullName,role)).FullName;
            string b=Dir("base"),d=Dir("donor"),s=Dir("stock");
            string output=Path.Combine(root.FullName,"review");
            void Prop(string dir,string device,int version)=>File.WriteAllText(Path.Combine(dir,"build.prop"),
                $"ro.product.system.device={device}\nro.system.product.cpu.abi=arm64-v8a\nro.system.build.version.release={version}\n");
            Prop(b,"test_device",15);Prop(d,"different_device",16);Prop(s,"test_device",15);
            byte[] boot=new byte[12288];"ANDROID!"u8.CopyTo(boot);
            void U32(int offset,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(boot.AsSpan(offset),value);
            U32(8,3);U32(12,4);U32(20,1584);U32(40,4);
            "abc"u8.CopyTo(boot.AsSpan(4096));
            File.WriteAllBytes(Path.Combine(b,"boot.img"),boot);
            // Isolated raw ARM64 kernel and supported ramdisk evidence fixtures.
            using(var configBytes=new MemoryStream())
            {
                using(var gzip=new System.IO.Compression.GZipStream(configBytes,System.IO.Compression.CompressionLevel.Optimal,true))
                    gzip.Write("CONFIG_EXT4_FS=y\n# CONFIG_EROFS_FS is not set\n"u8);
                byte[] kernel=new byte[4096];"ARMd"u8.CopyTo(kernel.AsSpan(56));
                "Linux version 6.6.1-test (builder)"u8.CopyTo(kernel.AsSpan(128));
                "IKCFG_ST"u8.CopyTo(kernel.AsSpan(512));
                configBytes.ToArray().CopyTo(kernel,520);
                "IKCFG_ED"u8.CopyTo(kernel.AsSpan(520+(int)configBytes.Length));
                var k=BootContentEvidence.ReadKernel(new MemoryStream(kernel),new("kernel",0,kernel.Length));
                Check(k.Release=="6.6.1-test"&&k.ConfigurationStatus=="observed"&&
                    k.Options["CONFIG_EXT4_FS"]=="built-in"&&k.Options["CONFIG_EROFS_FS"]=="disabled","Kernel evidence mismatch.");
                using var gzKernel=new MemoryStream();
                using(var gzip=new System.IO.Compression.GZipStream(gzKernel,System.IO.Compression.CompressionLevel.Optimal,true))
                    gzip.Write(kernel);
                using var lzKernel=new MemoryStream();
                Lz4LegacyFrame.Encode(kernel,lzKernel);
                foreach(var pair in new[]{(Data:gzKernel.ToArray(),Format:"gzip"),(Data:lzKernel.ToArray(),Format:"lz4-legacy")})
                {
                    var decoded=BootContentEvidence.ReadKernel(new MemoryStream(pair.Data),new("kernel",0,pair.Data.Length));
                    Check(decoded.Compression==pair.Format&&decoded.Release==k.Release&&
                        decoded.Options["CONFIG_EXT4_FS"]=="built-in","Compressed kernel evidence mismatch.");
                }
                byte[] malformed=[0x1f,0x8b,0xff,0xff];
                Check(BootContentEvidence.ReadKernel(new MemoryStream(malformed),new("kernel",0,malformed.Length)).Release==null,
                    "Malformed kernel accepted.");
            }
            byte[] ramdisk=CpioArchive.Write([new("fstab.test",1,0x81a4,0,0,1,0,0,0,0,0,false,
                "system /system ext4 ro logical,first_stage_mount,avb\n"u8.ToArray()),
                new("init.rc",2,0x81a4,0,0,1,0,0,0,0,0,false,"service test /system/bin/test\n    class core\n"u8.ToArray())],1024*1024);
            var ram=BootContentEvidence.ReadRamdisk(new MemoryStream(ramdisk),new("ramdisk",0,ramdisk.Length));
            Check(ram.Status=="observed"&&ram.Entries==2&&ram.InitScripts==1&&ram.Services==1&&
                ram.Mounts.Single().FirstStage&&ram.Mounts.Single().Verified,"Ramdisk evidence mismatch.");
            byte[] fs=VirtualImageChecks.Erofs((byte)'b');
            File.WriteAllBytes(Path.Combine(b,"vendor.img"),fs);
            File.WriteAllBytes(Path.Combine(d,"system.img"),fs);
            File.WriteAllBytes(Path.Combine(s,"system.img"),fs);
            File.WriteAllBytes(Path.Combine(d,"product.img"),boot);
            var project=new PortProject(1,"Universal","","",b,d,s,output,1024*1024);
            var snapshot=await ProjectPlanner.AnalyzeAsync(project);
            Check(ProjectPlanner.CanPrepare(snapshot),"Valid generic project was blocked.");
            string[] selected=snapshot.Analysis.Candidates.Where(ProjectPlanner.Eligible).Select(c=>c.Partition).ToArray();
            Check(selected.Length==3&&!selected.Contains("product"),"Unsupported optional image selected automatically.");
            Check(snapshot.Analysis.Profile.Codename=="test_device"&&snapshot.Analysis.Profile.DonorAndroid==16,
                "Automatic identity mismatch.");
            string saved=Path.Combine(root.FullName,"project.json");
            project.SaveNew(saved);Check(PortProject.ReadFile(saved)==PortProject.Validate(project),"Project roundtrip mismatch.");
            var result=await ProjectPlanner.ExecuteAsync(snapshot,selected);
            Check(!result.FlashEnabled&&result.Status=="REVIEW_WORKSPACE"&&result.Partitions.Count==3,"Review execution mismatch.");
            foreach(var p in result.Partitions)
                Check(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(output,p.File))))==p.Sha256,"Staged hash mismatch.");
            Check(File.Exists(Path.Combine(output,"port-manifest.json")),"Review manifest missing.");
            string compareBase=Path.Combine(b,"system.img");
            File.WriteAllBytes(compareBase,VirtualImageChecks.Erofs((byte)'c'));
            try
            {
                var pairSnapshot=await ProjectPlanner.AnalyzeAsync(project);
                var components=ProjectComponentComparison.Analyze(pairSnapshot,project.MaxBytes);
                Check(components.PairedPartitions==1&&!components.CompatibilityVerified&&!components.FlashEnabled&&
                    components.Partitions.Single(p=>p.Partition=="system").Differences.Any(f=>f.Path=="/build.prop"&&
                        f.Status=="content-difference"&&f.BaseSha256!=f.DonorSha256),"Component comparison mismatch.");
                var limitedComponents=ProjectComponentComparison.Analyze(pairSnapshot,1);
                Check(limitedComponents.Partitions.Single(p=>p.Partition=="system").Unknown>0,"Component budget not enforced.");
                File.WriteAllBytes(compareBase,fs);
                await Reject(()=>Task.Run(()=>ProjectComponentComparison.Analyze(pairSnapshot,project.MaxBytes)));
            }
            finally{File.Delete(compareBase);}
            var workspaces=ProjectWorkspacePreparer.Prepare(result,project.MaxBytes);
            Check(!workspaces.FlashEnabled&&workspaces.Partitions.Count==3,"Workspace set mismatch.");
            Check(workspaces.Partitions.Count(x=>x.Status=="workspace-complete")==2&&
                workspaces.Partitions.Single(x=>x.Partition=="boot").Status=="image-only","Workspace classification mismatch.");
            Check(File.Exists(Path.Combine(output,"workspaces","workspace-set.json")),"Workspace report missing.");
            foreach(var row in workspaces.Partitions.Where(x=>x.Workspace!=null))
            {
                string manifest=Path.Combine(workspaces.Directory,row.Workspace!,"workspace.json");
                Check(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(manifest)))==row.ManifestSha256,"Workspace manifest hash mismatch.");
            }
            string superFile=Path.Combine(root.FullName,"super.img");
            byte[] super=SuperMetadataChecks.CreateImage();
            super.AsSpan(13312,1024).CopyTo(super.AsSpan(12288,1024));
            super.AsSpan(15360,1024).CopyTo(super.AsSpan(14336,1024));
            File.WriteAllBytes(superFile,super);
            // The one-partition fixture deliberately has no vendor; the full automatic plan must fail.
            await Reject(()=>ProjectSuperRecipePlanner.GenerateAsync(workspaces,superFile,project.MaxBytes));
            var system=workspaces.Partitions.Single(x=>x.Partition=="system");
            var subset=workspaces with{Partitions=[system],ContentBytes=system.ContentBytes};
            var plan=await ProjectSuperRecipePlanner.GenerateAsync(subset,superFile,project.MaxBytes);
            Check(!plan.FlashEnabled&&plan.Preview.MaximumSizeBudget.AggregateFits&&
                plan.Preview.Recipe.Partitions.Single().Partition=="system_a"&&
                plan.Preview.Recipe.Partitions.Single().Rebuild.MaxImageBytes==4096&&
                plan.Preview.Recipe.Partitions.Single().Rebuild.Backend=="native-erofs","Automatic Super recipe mismatch.");
            string pipelinePath=Path.Combine(output,"super-pipeline.json");
            PipelineRecipeGenerator.SaveRecipe(pipelinePath,plan.Preview);
            Check(PortPipelineRecipe.ReadFile(pipelinePath).SourceSha256==Convert.ToHexStringLower(SHA256.HashData(super)),"Recipe pin mismatch.");
            await Reject(()=>ProjectSuperRecipePlanner.GenerateAsync(subset with{Partitions=[system with{Status="review-required"}]},superFile,project.MaxBytes));
            await Reject(()=>ProjectSuperRecipePlanner.GenerateAsync(subset with{Partitions=[system with{ManifestSha256=new string('0',64)}]},superFile,project.MaxBytes));
            super[14336+900]^=1;File.WriteAllBytes(superFile,super);
            await Reject(()=>ProjectSuperRecipePlanner.GenerateAsync(subset,superFile,project.MaxBytes));
            // Full two-partition layout with enough room for native filesystem metadata.
            string fullSuper=Path.Combine(root.FullName,"full-super.img");
            byte[] original=SuperMetadataChecks.CreateImage();
            var metadata=SuperMetadataReader.Read(new MemoryStream(original),1);
            const int capacity=1024*1024,partBytes=128*1024;
            byte[] full=new byte[capacity];
            original.AsSpan(0,12288).CopyTo(full);
            var template=metadata with
            {
                Devices=[metadata.Devices[0] with{SizeBytes=capacity}],
                Groups=[metadata.Groups[0] with{MaximumBytes=capacity-20480,UsedBytes=3*partBytes}],
                Partitions=[metadata.Partitions[0] with{SizeBytes=partBytes,Extents=[new(partBytes/512,0,40,0)]},
                    new SuperPartition("vendor_a","test",1,partBytes,[new(partBytes/512,0,40+partBytes/512,0)]),
                    new SuperPartition("product_a","test",1,partBytes,[new(partBytes/512,0,40+2*partBytes/512,0)])]
            };
            byte[] slot=SuperMetadataWriter.Encode(template);
            for(int i=0;i<4;i++)slot.CopyTo(full,12288+i*1024);
            fs.CopyTo(full,40*512+2*partBytes);
            File.WriteAllBytes(fullSuper,full);
            var localProject=project with{OutputDirectory=Path.Combine(root.FullName,"local-project-test")};
            var inputPins=snapshot.Analysis.Sources.SelectMany(s=>s.Images.Select(i=>new RealProjectChecks.InputPin(s.Role,i.Name,i.Sha256))).ToArray();
            var localRecipe=new RealProjectChecks.Recipe(1,saved,fullSuper,
                Convert.ToHexStringLower(SHA256.HashData(full)),snapshot.ProfileSha256,snapshot.AdapterSha256,inputPins,selected);
            var local=await RealProjectChecks.Run(localRecipe,localProject,default);
            Check(local.Status=="OFFLINE_REVIEW_COMPLETED"&&local.Completed==6&&local.Total==6&&
                !local.FlashEnabled&&!local.CompatibilityVerified,"Local project test harness mismatch.");
            var invalid=await RealProjectChecks.Run(localRecipe with{SourceSuperSha256=new string('0',64)},
                localProject with{OutputDirectory=Path.Combine(root.FullName,"local-project-reject")},default);
            Check(invalid.Status=="FAILED"&&invalid.Completed==0&&invalid.Stages.Single().Name=="input-pins",
                "Local project harness accepted wrong source pin.");
            var fullPlan=await ProjectSuperRecipePlanner.GenerateAsync(workspaces,fullSuper,project.MaxBytes);
            string builtDir=Path.Combine(output,"built-super");
            var progress=new List<(int Done,int Total,string Phase)>();
            var built=await PortPipelineExecutor.RunAsync(fullPlan.SourceSuper,builtDir,fullPlan.Preview.Recipe,
                progress:(done,total,phase)=>progress.Add((done,total,phase)));
            Check(!built.FlashEnabled&&built.Partitions.Count==2&&built.Status=="EXPERIMENTAL_SUPER","Integrated Super result mismatch.");
            Check(built.SuperSha256==Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(builtDir,built.SuperFile))))&&
                File.ReadAllBytes(fullSuper).SequenceEqual(full),"Integrated Super digest or source mismatch.");
            Check(progress.First().Done==0&&progress.Last()==(2,3,"super-resize"),"Integrated pipeline progress mismatch.");
            string failed=Path.Combine(output,"failed-super");
            full[40*512]^=1;File.WriteAllBytes(fullSuper,full);
            await Reject(()=>PortPipelineExecutor.RunAsync(fullPlan.SourceSuper,failed,fullPlan.Preview.Recipe));
            Check(!Directory.Exists(failed),"Changed Super published output.");
            full[40*512]^=1;File.WriteAllBytes(fullSuper,full);
            try
            {
                await PortPipelineExecutor.RunAsync(fullPlan.SourceSuper,failed,fullPlan.Preview.Recipe,new CancellationToken(true));
                throw new Exception("Canceled build accepted.");
            }
            catch(OperationCanceledException){}
            Check(!Directory.Exists(failed),"Canceled build published output.");
            string zipPath=Path.Combine(output,"review.zip");
            var exported=await ProjectReviewExport.ExportAsync(result,fullPlan,built,zipPath);
            Check(exported.Manifest.IntegrityVerified&&!exported.Manifest.FlashEnabled&&!exported.Manifest.CompatibilityVerified&&
                exported.Manifest.Partitions.Count==3&&exported.Manifest.Files.Count==2,"Review archive verdict mismatch.");
            using(var zip=System.IO.Compression.ZipFile.OpenRead(zipPath))
            {
                Check(zip.Entries.Count==5&&zip.GetEntry("review/super.img")!=null&&zip.GetEntry("reference/boot.img")!=null&&
                    zip.GetEntry("manifest.json")!=null&&zip.GetEntry("SHA256SUMS.txt")!=null,"Review archive entries missing.");
                using var superEntry=zip.GetEntry("review/super.img")!.Open();
                Check(Convert.ToHexStringLower(SHA256.HashData(superEntry))==built.SuperSha256,"Review archive Super hash mismatch.");
            }
            string finalZip=Path.Combine(output,"review-with-diagnostics.zip");
            var finalExport=await ProjectReviewExport.ExportAsync(result,fullPlan,built,finalZip,includeFinalDiagnostics:true);
            Check(finalExport.Manifest.Files.Count==3&&!finalExport.Manifest.CompatibilityVerified,"Final diagnostics manifest mismatch.");
            using(var zip=System.IO.Compression.ZipFile.OpenRead(finalZip))
            {
                var reportEntry=zip.GetEntry("reports/final-compatibility.json")??throw new Exception("Final diagnostics missing.");
                using var input=reportEntry.Open();
                var report=System.Text.Json.JsonSerializer.Deserialize<ProjectFinalCompatibilityReport>(input,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
                Check(report.SuperSha256==built.SuperSha256&&report.Scanned.Count==3&&report.NotScanned.Contains("boot")&&
                    !report.Scanned.Single(p=>p.Partition=="product_a").Rebuilt&&
                    report.Report.Workspaces==3&&!report.CompatibilityVerified&&!report.FlashEnabled,"Final diagnostic provenance mismatch.");
                var bootEvidence=report.Boot?.Single()??throw new Exception("Missing reference boot evidence.");
                Check(bootEvidence.Partition=="boot"&&bootEvidence.HeaderVersion==4&&
                    bootEvidence.Sections.Any(s=>s.Name=="kernel"&&s.Sha256==Convert.ToHexStringLower(SHA256.HashData("abc"u8)))&&
                    bootEvidence.KernelReleaseStatus=="unknown"&&bootEvidence.Ramdisks?.Single().Status=="unavailable","Boot evidence mismatch.");
                Check(report.BootFindings?.Any(f=>f.Area=="kernel-filesystem"&&f.Status=="unknown")==true,"Unknown kernel support was not reported.");
                Check(report.AdaptationAdvice?.Items.Any(f=>f.Code=="filesystem-support-unknown")==true&&
                    report.AdaptationAdvice.Items.Any(f=>f.Code=="runtime-unverified")&&
                    !report.AdaptationAdvice.FlashEnabled,"Adaptation advice missing.");
            }
            Check(!Directory.EnumerateDirectories(builtDir,".final-diagnostics-*").Any(),"Final diagnostics temporary data leaked.");
            string rejectedZip=Path.Combine(output,"rejected.zip");
            string builtImage=Path.Combine(builtDir,built.SuperFile);
            byte[] pristine=File.ReadAllBytes(builtImage);byte[] damaged=(byte[])pristine.Clone();damaged[^1]^=1;
            File.WriteAllBytes(builtImage,damaged);
            await Reject(()=>ProjectReviewExport.ExportAsync(result,fullPlan,built,rejectedZip));
            await Reject(()=>ProjectFinalCompatibility.AnalyzeAsync(result,fullPlan,built,0,1024*1024));
            File.WriteAllBytes(builtImage,pristine);
            try
            {
                await ProjectReviewExport.ExportAsync(result,fullPlan,built,rejectedZip,new CancellationToken(true));
                throw new Exception("Canceled export accepted.");
            }
            catch(OperationCanceledException){}
            Check(!File.Exists(rejectedZip)&&!Directory.EnumerateFiles(output,"*.partial").Any(),"Failed archive published output.");
            // Use isolated text ledgers to exercise review-only adaptation without changing source IMG.
            string systemWs=Path.Combine(workspaces.Directory,"system"),vendorWs=Path.Combine(workspaces.Directory,"vendor");
            string ReplaceText(string ws,string path,string content,out long bytes)
            {
                var m=ImageWorkspace.ReadManifest(ws);
                var old=m.Entries.Single(e=>e.Path=="/build.prop");
                byte[] data=System.Text.Encoding.UTF8.GetBytes(content);
                File.WriteAllBytes(Path.Combine(ws,"blobs",old.Blob!),data);
                var entries=m.Entries.Select(e=>e.Path==old.Path?e with{Path=path,
                    Node=e.Node with{Name=path.Split('/').Last(),Size=(ulong)data.Length},
                    Sha256=Convert.ToHexStringLower(SHA256.HashData(data))}:e).ToArray();
                if(path.StartsWith("/etc/",StringComparison.Ordinal))
                    entries=entries.Append(new WorkspaceEntry("/etc",new VirtualNode("etc",999,0x41ed,0,0,0),null,null,null,[],"directory","read")).ToArray();
                bytes=m.ContentBytes-(long)old.Node.Size+data.Length;
                string manifest=Path.Combine(ws,"workspace.json");
                File.WriteAllText(manifest,System.Text.Json.JsonSerializer.Serialize(m with{Entries=entries,ContentBytes=bytes},
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
                return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(manifest)));
            }
            string propText="ro.product.model=Donor\nro.build.fingerprint=unchanged\n";
            string sysPin=ReplaceText(systemWs,"/build.prop",propText,out long sysBytes);
            string fstabText="system /system ext4 ro,noatime logical,avb\n";
            string venPin=ReplaceText(vendorWs,"/etc/fstab.test",fstabText,out long venBytes);
            var adaptedSet=workspaces with{ContentBytes=sysBytes+venBytes,Partitions=workspaces.Partitions.Select(r=>
                r.Partition=="system"?r with{ContentBytes=sysBytes,ManifestSha256=sysPin}:
                r.Partition=="vendor"?r with{ContentBytes=venBytes,ManifestSha256=venPin}:r).ToArray()};
            var adaptPlan=await ProjectSuperRecipePlanner.GenerateAsync(adaptedSet,fullSuper,project.MaxBytes);
            var identity=BuildPropertyReader.Read(new StringReader("ro.product.model=Target longer name\n"));
            var adaptation=ProjectAdaptationPlanner.Generate(adaptedSet,adaptPlan,identity,project.MaxBytes);
            Check(adaptation.Changes==2&&adaptation.Files==2&&!adaptation.FlashEnabled&&!adaptation.CompatibilityVerified,
                "Adaptation proposal mismatch.");
            var choice=adaptation.Choices!.Single(c=>c.Kind=="property");
            var chosen=ProjectAdaptationPlanner.Generate(adaptedSet,adaptPlan,identity,project.MaxBytes,selection:[choice]);
            Check(chosen.Changes==1&&chosen.Choices!.Single()==choice&&
                chosen.Plan.Preview.Recipe.Partitions.Single(j=>j.Partition=="vendor_a").Patch==null,
                "Unselected adaptation was included.");
            await Reject(()=>Task.Run(()=>ProjectAdaptationPlanner.Generate(adaptedSet,adaptPlan,identity,project.MaxBytes,
                selection:[choice with{After="stale"}])));
            var comparison=ProjectAdaptationReview.Compare(adaptedSet,adaptPlan,chosen,0,1024*1024);
            Check(!comparison.Before.PatchedInputs&&comparison.After.PatchedInputs&&!comparison.FlashEnabled&&
                !comparison.CompatibilityVerified,"Adaptation comparison verdict mismatch.");
            string session=Path.Combine(output,"adaptation-session");
            ProjectAdaptationReview.SaveSession(session,adaptPlan,chosen,comparison);
            Check(Directory.GetFiles(session).Length==4&&
                PortPipelineRecipe.ReadFile(Path.Combine(session,"original-recipe.json")).Partitions.All(j=>j.Patch==null)&&
                PortPipelineRecipe.ReadFile(Path.Combine(session,"selected-recipe.json")).Partitions.Count(j=>j.Patch!=null)==1,
                "Adaptation session preservation mismatch.");
            foreach(var job in adaptation.Plan.Preview.Recipe.Partitions)
            {
                var patch=job.Patch??throw new Exception("Missing reviewed patch.");
                string patchedDir=Path.Combine(output,"patched-"+job.Partition);
                var applied=WorkspacePatchExecutor.Apply(job.Workspace,patchedDir,patch);
                var edited=patch.Edits.Single();
                var ledger=ImageWorkspace.ReadManifest(patchedDir);
                string updated=File.ReadAllText(Path.Combine(patchedDir,"blobs",ledger.Entries.Single(e=>e.Path==edited.Path).Blob!));
                Check(job.Partition=="system_a"?updated=="ro.product.model=Target longer name\nro.build.fingerprint=unchanged\n":
                    updated=="system /system erofs ro,noatime logical,avb\n","Text adaptation changed unexpected data.");
                Check(!applied.FlashEnabled,"Patched workspace approved flashing.");
            }
            Check(adaptPlan.Preview.Recipe.Partitions.All(j=>j.Patch==null),"Original recipe modified.");
            var diagnostic=ProjectCompatibility.Analyze(adaptedSet,adaptation.Plan,0,1024*1024);
            Check(diagnostic.PatchedInputs&&diagnostic.Report.Workspaces==2&&!diagnostic.CompatibilityVerified&&
                !diagnostic.FlashEnabled&&diagnostic.Report.Init!=null,"Patched compatibility review mismatch.");
            Check(diagnostic.Report.Findings.Any(f=>f.Status=="coverage-incomplete")&&
                diagnostic.Report.Findings.Any(f=>f.Status=="config-unknown"),"Missing evidence silently accepted.");
            Check(!Directory.EnumerateDirectories(adaptedSet.Directory,".diagnostics-*").Any(),"Diagnostic copy leaked.");
            string diagnosticPath=Path.Combine(output,"compatibility.json");
            ProjectCompatibility.SaveReport(diagnosticPath,diagnostic);
            Check(File.Exists(diagnosticPath),"Compatibility report missing.");
            var originalDiagnostic=ProjectCompatibility.Analyze(adaptedSet,adaptPlan,0,1024*1024);
            Check(!originalDiagnostic.PatchedInputs&&!originalDiagnostic.FlashEnabled,"Unpatched review mismatch.");
            var manual=originalDiagnostic.ComponentReview??throw new Exception("Component review missing.");
            Check(manual.Tasks.Any(t=>t.Area=="hal"&&t.EvidenceStatus=="coverage-incomplete")&&
                manual.Tasks.Any(t=>t.Area=="elf"&&t.EvidenceStatus=="not-scanned")&&!manual.FlashEnabled,
                "Missing component evidence was not reported.");
            var synthetic=originalDiagnostic.Report with
            {
                Elf=new ElfDependencyReport(2,1,16,true,false,[],
                    [new ElfDependencyFinding(0,"/lib64/libtest.so","libneeded.so","multiple-candidates",
                        [new ElfDependencyCandidate(1,"/lib64/libneeded.so"),new ElfDependencyCandidate(0,"/lib64/libneeded.so")])]),
                Init=new InitReview(1,1,0,[new InitFinding("vendor_a","/etc/init/test.rc",1,"executable-not-observed","/vendor/bin/test")],false)
            };
            var reviewTasks=ProjectComponentReview.Generate(synthetic,["system_a","vendor_a"]);
            Check(reviewTasks.Tasks.Any(t=>t.Area=="elf"&&t.Partition=="system_a"&&t.Subject=="libneeded.so"&&
                t.Candidates.Contains("vendor_a:/lib64/libneeded.so"))&&
                reviewTasks.Tasks.Any(t=>t.Area=="init"&&t.Partition=="vendor_a"&&t.Path=="/etc/init/test.rc")&&
                !reviewTasks.CompatibilityVerified,"File-specific component review mismatch.");
            Check(comparison.Before.ComponentReview!=null&&comparison.After.ComponentReview!=null,
                "Before/after component review missing.");
            try
            {
                ProjectCompatibility.Analyze(adaptedSet,adaptPlan,0,1024*1024,new CancellationToken(true));
                throw new Exception("Canceled diagnostics accepted.");
            }
            catch(OperationCanceledException){}
            Check(!Directory.EnumerateDirectories(adaptedSet.Directory,".diagnostics-*").Any(),"Canceled diagnostic leaked.");
            await Reject(()=>Task.Run(()=>ProjectAdaptationPlanner.Generate(adaptedSet,adaptPlan,identity,sysBytes+venBytes)));
            Directory.Delete(workspaces.Directory,true);
            var limited=ProjectWorkspacePreparer.Prepare(result,result.Bytes);
            Check(limited.ContentBytes==0&&limited.Partitions.Count(x=>x.Status=="review-required")==2,"Workspace budget not enforced.");
            Directory.Delete(limited.Directory,true);
            try
            {
                ProjectWorkspacePreparer.Prepare(result,project.MaxBytes,new CancellationToken(true));
                throw new Exception("Canceled workspace export accepted.");
            }
            catch(OperationCanceledException){}
            Check(!Directory.Exists(workspaces.Directory),"Canceled export published output.");
            string stagedSystem=Path.Combine(output,result.Partitions.Single(x=>x.Partition=="system").File);
            File.AppendAllText(stagedSystem,"changed");
            await Reject(()=>Task.Run(()=>ProjectWorkspacePreparer.Prepare(result,project.MaxBytes)));
            Check(!Directory.Exists(workspaces.Directory)&&!Directory.EnumerateDirectories(output,".romforge-workspaces-*").Any(),"Failed export published output.");
            File.WriteAllBytes(Path.Combine(d,"system.img"),boot);
            var broken=await ProjectPlanner.AnalyzeAsync(project with{OutputDirectory=Path.Combine(root.FullName,"broken")});
            Check(!ProjectPlanner.CanPrepare(broken)&&broken.Analysis.Issues.Any(x=>x.Code=="required-image"),"Invalid mandatory image not blocked.");
            await Reject(()=>ProjectPlanner.ExecuteAsync(broken,selected));
            Check(!Directory.Exists(broken.Project.OutputDirectory),"Invalid project published output.");
            File.WriteAllBytes(Path.Combine(d,"system.img"),fs);
            var changed=await ProjectPlanner.AnalyzeAsync(project with{OutputDirectory=Path.Combine(root.FullName,"changed")});
            byte[] altered=(byte[])fs.Clone();altered[^1]^=1;File.WriteAllBytes(Path.Combine(d,"system.img"),altered);
            await Reject(()=>ProjectPlanner.ExecuteAsync(changed,selected));
            Check(!Directory.Exists(changed.Project.OutputDirectory),"Changed source published output.");
        }
        finally{root.Delete(true);}
    }
}
