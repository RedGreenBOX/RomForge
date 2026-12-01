using RomForge.Core;

internal static class BinaryTransferChecks
{
    private static void Check(bool value){if(!value)throw new Exception("Binary transfer assertion failed.");}
    internal static async Task Run()
    {
        byte[] bytes=new byte[512*4096];
        new Random(281).NextBytes(bytes);
        // Reuse public boot path with a short-reading source and exact boundaries.
        using var source=new ShortReadStream(bytes);
        using var output=new MemoryStream();
        BootImageReader.CopySection(source,new BootSection("range",512,bytes.Length-1024),output,bytes.Length);
        Check(output.ToArray().AsSpan().SequenceEqual(bytes.AsSpan(512,bytes.Length-1024)));
        long position=output.Position;
        BootImageReader.CopySection(source,new BootSection("empty",0,0),output,0);
        Check(output.Position==position&&source.Position==0);
        await Task.CompletedTask;
        Console.WriteLine("Binary transfer range, zero-length and short reads verified.");
    }
}
