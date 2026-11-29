using System.Security.Cryptography;
namespace RomForge.Core;

public sealed record ElfScanEntry(int Workspace,string Path,ElfInfo Info,ElfSymbolInventory? Symbols=null);
public sealed record ElfScanIssue(int Workspace,string Path,string Reason);
public sealed record ElfDependencyCandidate(int Workspace,string Path);
public sealed record ElfDependencyFinding(int Workspace,string Consumer,string Needed,string Status,IReadOnlyList<ElfDependencyCandidate> Candidates);
public sealed record ElfDependencyReport(int Workspaces,int ElfFiles,long ScannedBytes,bool ScanComplete,bool LinkerCompatibilityVerified,
    IReadOnlyList<ElfScanIssue> Issues,IReadOnlyList<ElfDependencyFinding> Dependencies,ElfSymbolReport? Symbols=null);

/// <summary>Find candidate SONAME/basename providers of the same ELF class and machine in supplied workspaces.</summary>
public static class ElfDependencyResolver
{
    public static ElfDependencyReport Scan(IReadOnlyList<string> workspaces,long maxScanBytes,CancellationToken token=default,bool scanSymbols=false)
    {
        if(workspaces.Count is <1 or >16||maxScanBytes<0)throw new ArgumentException("Invalid scan limits.");
        var roots=workspaces.Select(Path.GetFullPath).ToArray();
        if(roots.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=roots.Length)throw new InvalidDataException("Duplicate workspaces.");
        var entries=new List<ElfScanEntry>();var issues=new List<ElfScanIssue>();long scanned=0;bool complete=true;
        int nodes=0;long deps=0,symbolNames=0,symbolChars=0;int unsupportedSymbols=0;
        for(int i=0;i<roots.Length;i++)
        {
            var manifest=ImageWorkspace.ReadManifest(roots[i]);
            if(!manifest.TraversalComplete){complete=false;issues.Add(new(i,"/","incomplete-traversal"));}
            foreach(var e in manifest.Entries)
            {
                token.ThrowIfCancellationRequested();
                if(++nodes>250000)throw new InvalidDataException("ELF scan entry limit exceeded.");
                if(e.Node.Type==0xa000){complete=false;issues.Add(new(i,e.Path,"symlink-not-resolved"));continue;}
                if(e.Node.Type!=0x8000)continue;
                if(e.ContentStatus!="exported"||e.Blob==null||e.Sha256==null)
                {complete=false;issues.Add(new(i,e.Path,"content-unavailable"));continue;}
                if(e.Blob.Length!=12||!e.Blob.EndsWith(".bin",StringComparison.Ordinal)||!e.Blob[..8].All(char.IsAsciiDigit))
                    throw new InvalidDataException("Invalid workspace blob name.");
                if(e.Node.Size>(ulong)(maxScanBytes-scanned))
                {complete=false;issues.Add(new(i,e.Path,"scan-budget"));continue;}
                string path=Path.Combine(roots[i],"blobs",e.Blob);
                ImageWorkspace.Ordinary(path);
                using var input=File.OpenRead(path);
                if((ulong)input.Length!=e.Node.Size)throw new InvalidDataException("Workspace blob size mismatch.");
                scanned+=input.Length;
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer=new byte[65536];int n;int prefixLength=0;byte[] prefix=new byte[4];
                while((n=input.Read(buffer))!=0)
                {
                    token.ThrowIfCancellationRequested();hash.AppendData(buffer,0,n);
                    int keep=Math.Min(n,4-prefixLength);
                    if(keep>0){buffer.AsSpan(0,keep).CopyTo(prefix.AsSpan(prefixLength));prefixLength+=keep;}
                }
                if(Convert.ToHexStringLower(hash.GetHashAndReset())!=SuperBuildRecipe.Digest(e.Sha256))
                    throw new InvalidDataException("Workspace blob hash mismatch.");
                if(prefixLength!=4||!prefix.AsSpan().SequenceEqual(new byte[]{0x7f,69,76,70}))continue;
                try
                {
                    input.Position=0;var info=ElfInspector.Read(input);
                    deps=checked(deps+info.Needed.Count);
                    if(entries.Count>=50000||deps>500000)throw new InvalidOperationException("ELF inventory limit exceeded.");
                    ElfSymbolInventory? symbols=null;
                    if(scanSymbols)
                    {
                        try
                        {
                            symbols=ElfSymbolReader.Read(input,token);
                            symbolNames=checked(symbolNames+symbols.Required.Count+symbols.Exported.Count);
                            symbolChars=checked(symbolChars+symbols.Required.Sum(s=>(long)s.Length)+symbols.Exported.Sum(s=>(long)s.Length));
                            if(symbolNames>2_000_000||symbolChars>64L*1024*1024)throw new InvalidOperationException("Symbol inventory budget exceeded.");
                        }
                        catch(Exception error) when(error is InvalidDataException or NotSupportedException or EndOfStreamException or System.Text.DecoderFallbackException)
                        {unsupportedSymbols++;issues.Add(new(i,e.Path,"symbols-unavailable: "+error.Message));}
                    }
                    entries.Add(new(i,e.Path,info,symbols));
                }
                catch(Exception error) when(error is InvalidDataException or NotSupportedException or EndOfStreamException or System.Text.DecoderFallbackException)
                {complete=false;issues.Add(new(i,e.Path,"ELF-unreadable: "+error.Message));}
            }
        }
        var lookup=new Dictionary<(int Bits,ushort Machine,string Name),List<ElfDependencyCandidate>>();
        foreach(var e in entries)
        {
            string basename=e.Path.Split('/').Last();
            foreach(string name in new[]{basename,e.Info.Soname}.OfType<string>().Distinct(StringComparer.Ordinal))
            {
                if(name.Contains('/')||name.Contains('\\'))continue;
                var key=(e.Info.Bits,e.Info.Machine,name);
                if(!lookup.TryGetValue(key,out var candidates))lookup[key]=candidates=new();
                candidates.Add(new(e.Workspace,e.Path));
            }
        }
        var findings=new List<ElfDependencyFinding>();long references=0;
        foreach(var e in entries)
        foreach(string needed in e.Info.Needed.Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var candidates=lookup.GetValueOrDefault((e.Info.Bits,e.Info.Machine,needed));
            int count=candidates?.Count??0;
            references+=Math.Min(count,32);
            if(references>1000000)throw new InvalidDataException("ELF dependency report limit exceeded.");
            string status=count==0?(complete?"not-observed":"unknown"):count==1?"candidate-found":"multiple-candidates";
            findings.Add(new(e.Workspace,e.Path,needed,status,candidates?.Take(32).ToArray()??Array.Empty<ElfDependencyCandidate>()));
        }
        ElfSymbolReport? report=null;
        if(scanSymbols)
        {
            var providerSymbols=entries.Where(e=>e.Symbols!=null).ToDictionary(e=>(e.Workspace,e.Path),
                e=>e.Symbols!.Exported.ToHashSet(StringComparer.Ordinal));
            var rows=new List<ElfSymbolFinding>();long required=0,matched=0,probes=0;
            foreach(var e in entries.Where(x=>x.Symbols!=null))
            {
                var providers=new HashSet<(int,string)>();
                foreach(string needed in e.Info.Needed.Distinct(StringComparer.Ordinal))
                    if(lookup.TryGetValue((e.Info.Bits,e.Info.Machine,needed),out var candidates))
                        foreach(var c in candidates)
                        {
                            providers.Add((c.Workspace,c.Path));
                            if(providers.Count>4096)throw new InvalidOperationException("Symbol provider limit exceeded.");
                        }
                foreach(string name in e.Symbols!.Required)
                {
                    token.ThrowIfCancellationRequested();required++;
                    bool found=false;
                    foreach(var p in providers)
                    {
                        if(++probes>50_000_000)throw new InvalidOperationException("Symbol lookup budget exceeded.");
                        if(providerSymbols.TryGetValue(p,out var exports)&&exports.Contains(name)){found=true;break;}
                    }
                    if(found){matched++;continue;}
                    if(rows.Count>=50000)throw new InvalidOperationException("Symbol findings limit exceeded.");
                    rows.Add(new(e.Workspace,e.Path,name,"direct-provider-name-not-observed"));
                }
            }
            report=new(providerSymbols.Count,unsupportedSymbols,required,matched,rows.AsReadOnly(),false);
        }
        return new(roots.Length,entries.Count,scanned,complete,false,issues.AsReadOnly(),findings.AsReadOnly(),report);
    }
}
