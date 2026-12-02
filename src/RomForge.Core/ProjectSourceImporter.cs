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
            if(!Directory.EnumerateFiles(rom).Any(f=>Path.GetExtension(f).Equals(".img",StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("No supported partition images for this source.");
            token.ThrowIfCancellationRequested();
            Directory.Move(rom,destination);
            return destination;
        }
        finally{if(Directory.Exists(staging))Directory.Delete(staging,true);}
    }
}
