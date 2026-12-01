using RomForge.Core;
internal static class SuperDesktopChecks
{
    public static async Task Run()
    {
        var dir=Directory.CreateTempSubdirectory("romforge-super-desktop-");
        try
        {
            string a=Path.Combine(dir.FullName,"a.img"),b=Path.Combine(dir.FullName,"b.img");
            byte[] image=SuperMetadataChecks.CreateImage();
            await File.WriteAllBytesAsync(a,image);await File.WriteAllBytesAsync(b,image);
            var equal=await SuperImageOperations.CompareAsync(a,b,1,65536);
            if(!equal.Matches||equal.Differences.Count!=0)throw new Exception("Identical Super mismatch.");
            image[40*512]^=1;await File.WriteAllBytesAsync(b,image);
            var changed=await SuperImageOperations.CompareAsync(a,b,1,65536);
            if(changed.Matches||!changed.MetadataMatches||changed.Differences.Count!=1)throw new Exception("Super difference missing.");
            string output=Path.Combine(dir.FullName,"extracted");
            var extracted=await SuperImageOperations.ExtractAsync(b,output,1,["system_a"],65536);
            if(extracted.Count!=1||extracted.Bytes!=4096||File.ReadAllBytes(Path.Combine(output,"system_a.img"))[0]!=1)
                throw new Exception("Super extraction mismatch.");
            string sparse=Path.Combine(dir.FullName,"sparse.img");
            SparseConverter.EncodeFile(b,sparse);
            var equivalent=await SuperImageOperations.CompareAsync(b,sparse,1,65536);
            if(!equivalent.Matches||equivalent.Rebuilt.Format!="sparse")throw new Exception("Virtual Super comparison mismatch.");
            var sparseOutput=Path.Combine(dir.FullName,"sparse-extracted");
            await SuperImageOperations.ExtractAsync(sparse,sparseOutput,1,["system_a"],65536);
            if(!File.ReadAllBytes(Path.Combine(output,"system_a.img")).SequenceEqual(File.ReadAllBytes(Path.Combine(sparseOutput,"system_a.img"))))
                throw new Exception("Virtual Super extraction mismatch.");
            string invalid=Path.Combine(dir.FullName,"invalid");
            try{await SuperImageOperations.ExtractAsync(a,invalid,1,["system_a","system_a"],65536);throw new Exception("Duplicate partition accepted.");}
            catch(InvalidDataException){if(Directory.Exists(invalid))throw new Exception("Invalid output published.");}
            try{await SuperImageOperations.InspectAsync(a,1,1);throw new Exception("Limit ignored.");}
            catch(InvalidDataException){}
            try{await SuperImageOperations.InspectAsync(a,1,65536,new CancellationToken(true));throw new Exception("Cancellation ignored.");}
            catch(OperationCanceledException){}
        }
        finally{dir.Delete(true);}
    }
}
