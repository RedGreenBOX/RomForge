namespace RomForge.Core;

/// <summary>Prepares a source directory for the port wizard from supported ROM archives and full OTA payloads.</summary>
public static class ProjectSourceImporter
{
    public static async Task<string> ImportAsync(string archive,string destination,string role,long maxBytes,CancellationToken token=default)
    {
        if(role is not ("base" or "donor" or "stock")||maxBytes<=0)throw new ArgumentException("Invalid import role or budget.");
        token.ThrowIfCancellationRequested();
        destination=PipelinePaths.NewDirectory(destination);
        string parent=Path.GetDirectoryName(destination)??throw new IOException("Missing workspace parent.");
        string staging=Path.Combine(parent,".romforge-source-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            string rom=Path.Combine(staging,"rom");
            var imported=await RomArchiveImporter.ImportAsync(archive,rom,maxBytes,token);
            long used=imported.Files.Sum(f=>f.Bytes);
            var payload=imported.Files.SingleOrDefault(f=>f.Kind==ImageKind.Payload);
            if(payload!=null)
            {
                string path=Path.Combine(rom,payload.FileName);
                PayloadInventory inventory;
                using(var input=File.OpenRead(path))inventory=PayloadReader.Read(input,token:token);
                if(inventory.MinorVersion!=0||inventory.PartialUpdate)
                    throw new NotSupportedException("Full OTA payload required; incremental updates need original partition images.");
                var existing=imported.Files.Select(f=>f.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach(string part in inventory.Partitions.Where(p=>PortPlanner.IsSourcePartition(p,role)))
                {
                    token.ThrowIfCancellationRequested();
                    string name=part+".img";
                    if(!existing.Add(name))throw new InvalidDataException("Archive contains duplicate direct and payload partition: "+name);
                    if(used>=maxBytes)throw new InvalidDataException("Source workspace size limit exceeded.");
                    var result=PayloadReader.ExtractFile(path,Path.Combine(rom,name),part,maxBytes-used,token);
                    used=checked(used+result.Bytes);
                }
            }
            var super=imported.Files.Where(f=>f.FileName.Equals("super.img",StringComparison.OrdinalIgnoreCase)).SingleOrDefault();
            if(super!=null)
            {
                string superPath=Path.Combine(rom,super.FileName);
                await using var source=new FileStream(superPath,FileMode.Open,FileAccess.Read,FileShare.Read);
                using var sparse=super.Kind==ImageKind.Sparse?SparseImageStream.Open(source,maxBytes,token,leaveOpen:true):null;
                Stream image=sparse??(Stream)source;
                var partitions=ChooseSuperPartitions(image,role,token);
                foreach(var (name,partition) in partitions)
                {
                    if(partition.SizeBytes>(ulong)(maxBytes-used))throw new InvalidDataException("Source workspace size limit exceeded.");
                    string target=Path.Combine(rom,name+".img");
                    if(Directory.EnumerateFiles(rom).Any(f=>Path.GetFileName(f).Equals(name+".img",StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Duplicate direct and Super partition: "+name);
                    await using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    await SuperPartitionExtractor.CopyAsync(image,partition,output,token);
                    if((ulong)output.Length!=partition.SizeBytes)throw new InvalidDataException("Super extraction length mismatch.");
                    used=checked(used+(long)partition.SizeBytes);
                }
            }
            if(!Directory.EnumerateFiles(rom).Any(f=>Path.GetExtension(f).Equals(".img",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("No supported partition images for this source.");
            token.ThrowIfCancellationRequested();
            Directory.Move(rom,destination);
            return destination;
        }
        finally{if(Directory.Exists(staging))Directory.Delete(staging,true);}
    }

    private static IReadOnlyDictionary<string,SuperPartition> ChooseSuperPartitions(Stream image,string role,CancellationToken token)
    {
        var geometry=SuperGeometryReader.Read(image);
        Dictionary<string,SuperPartition>? chosen=null;
        for(uint slot=0;slot<geometry.MetadataSlotCount;slot++)
        {
            token.ThrowIfCancellationRequested();
            SuperMetadata metadata;
            try{metadata=SuperMetadataReader.Read(image,slot);}
            catch(InvalidDataException){continue;}
            if(metadata.Devices.Count!=1)throw new NotSupportedException("Multi-device Super is not supported by automatic import.");
            var rows=new Dictionary<string,SuperPartition>(StringComparer.OrdinalIgnoreCase);
            foreach(var p in metadata.Partitions)
            {
                if(p.SizeBytes==0)continue;
                string name=p.Name;
                if(name.EndsWith("_a",StringComparison.Ordinal)||name.EndsWith("_b",StringComparison.Ordinal))name=name[..^2];
                if(!PortPlanner.IsSourcePartition(name,role))continue;
                if(!rows.TryAdd(name,p))throw new InvalidDataException("Both A/B copies are populated; choose a slot with the advanced Super tools.");
            }
            if(rows.Count==0)continue;
            if(chosen==null){chosen=rows;continue;}
            if(chosen.Count!=rows.Count||chosen.Any(row=>!rows.TryGetValue(row.Key,out var other)||
                row.Value.Name!=other.Name||row.Value.SizeBytes!=other.SizeBytes||
                !row.Value.Extents.SequenceEqual(other.Extents)))
                throw new InvalidDataException("Super metadata slots disagree; use the advanced Super tools to select a slot.");
        }
        return chosen??throw new InvalidDataException("No supported logical partitions found in Super.");
    }
}
