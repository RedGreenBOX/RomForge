using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RomForge.Core;

var inspect = args.Length is > 0 and < 4 && args[0] == "inspect";
var valid = inspect ? args.Length is 2 or 3 && IsSlot(args, 2) : args.Length is 4 or 5 && IsSlot(args, 4);
if (!valid)
{
    Console.Error.WriteLine("Usage: RomForge.SuperCompare STOCK.img REBUILT.img TOOL_DIR REPORT.json [SLOT]");
    Console.Error.WriteLine("       RomForge.SuperCompare inspect SUPER.img [SLOT]");
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};

try
{
    if (inspect)
    {
        var slotNumber = args.Length == 3 ? uint.Parse(args[2], CultureInfo.InvariantCulture) : 0;
        var metadata = await InspectImage(args[1], slotNumber, cancellation.Token);
        await JsonSerializer.SerializeAsync(Console.OpenStandardOutput(), metadata,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }, cancellation.Token);
        Console.WriteLine();
        return 0;
    }

    var stock = Path.GetFullPath(args[0]);
    var rebuilt = Path.GetFullPath(args[1]);
    var toolDirectory = Path.GetFullPath(args[2]);
    var reportPath = Path.GetFullPath(args[3]);
    var slot = args.Length == 5 ? args[4] : "0";
    if (File.Exists(reportPath) || Directory.Exists(reportPath))
        throw new IOException($"Report path already exists: {reportPath}");
    if (!File.Exists(stock) || !File.Exists(rebuilt))
        throw new FileNotFoundException("Both input images must exist.");

    var work = Directory.CreateTempSubdirectory("romforge-super-");
    try
    {
        var before = await ReadImage(stock, "stock");
        var after = await ReadImage(rebuilt, "rebuilt");
        var differences = before.Partitions.Keys.Union(after.Partitions.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(name => new
            {
                name,
                stock = before.Partitions.GetValueOrDefault(name),
                rebuilt = after.Partitions.GetValueOrDefault(name)
            })
            .Where(partition => partition.stock != partition.rebuilt)
            .ToArray();
        var metadataMatches = before.Metadata == after.Metadata;
        var matches = metadataMatches && differences.Length == 0;

        var stagingReport = reportPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var report = new FileStream(stagingReport, FileMode.CreateNew, FileAccess.Write))
            {
                await JsonSerializer.SerializeAsync(report, new
                {
                    schemaVersion = 1,
                    slot = uint.Parse(slot, CultureInfo.InvariantCulture),
                    matches,
                    metadataMatches,
                    stock = before,
                    rebuilt = after,
                    differences
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }, cancellation.Token);
            }
            File.Move(stagingReport, reportPath);
        }
        finally
        {
            File.Delete(stagingReport);
        }

        Console.WriteLine(matches ? $"Images match for slot {slot}." : $"Differences found for slot {slot}.");
        Console.WriteLine(reportPath);
        return matches ? 0 : 1;
    }
    finally
    {
        work.Delete(recursive: true);
    }

    async Task<Image> ReadImage(string source, string label)
    {
        cancellation.Token.ThrowIfCancellationRequested();
        var directory = work.CreateSubdirectory(label);
        var raw = source;
        await using (var stream = File.OpenRead(source))
        {
            var header = new byte[8196];
            var read = await stream.ReadAtLeastAsync(header, header.Length, false, cancellation.Token);
            var kind = ImageProbe.Identify(header.AsSpan(0, read));
            if (kind == ImageKind.Sparse)
            {
                raw = Path.Combine(directory.FullName, "raw.img");
                var available = new DriveInfo(directory.FullName).AvailableFreeSpace;
                SparseConverter.ExpandFile(source, raw, available, cancellation.Token);
            }
            else if (kind != ImageKind.Super)
            {
                throw new InvalidDataException($"{label}: expected an Android super image, found {kind}.");
            }
        }
        var format = raw == source ? "raw" : "sparse";

        var dump = FindTool("lpdump", "lpdumps");
        var metadata = (await Run(dump, $"--slot={slot}", raw)).ReplaceLineEndings("\n").TrimEnd();
        if (!metadata.Contains("Partition table:", StringComparison.Ordinal))
            throw new InvalidDataException($"{label}: lpdump did not return logical partition metadata.");

        using var partitionTable = JsonDocument.Parse(await Run(dump, "--json", $"--slot={slot}", raw));
        var expected = new HashSet<string>(StringComparer.Ordinal);
        var unpackArguments = new List<string> { $"--slot={slot}" };
        foreach (var partition in partitionTable.RootElement.GetProperty("partitions").EnumerateArray())
        {
            if (!partition.GetProperty("is_dynamic").GetBoolean())
                continue;

            var name = partition.GetProperty("name").GetString();
            if (name is null || !Regex.IsMatch(name, @"\A[A-Za-z0-9_]+\z") || !expected.Add(name))
                throw new InvalidDataException($"{label}: invalid or duplicate partition name: {name}");
            unpackArguments.Add($"--partition={name}");
        }
        if (expected.Count == 0)
            throw new InvalidDataException($"{label}: no dynamic partitions found.");

        var extracted = directory.CreateSubdirectory("partitions");
        unpackArguments.Add(raw);
        unpackArguments.Add(extracted.FullName);
        await Run(FindTool("lpunpack"), unpackArguments.ToArray());
        var partitions = new SortedDictionary<string, Partition>(StringComparer.Ordinal);
        foreach (var file in extracted.EnumerateFiles("*.img"))
        {
            cancellation.Token.ThrowIfCancellationRequested();
            await using (var stream = file.OpenRead())
            {
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellation.Token));
                partitions.Add(Path.GetFileNameWithoutExtension(file.Name), new Partition(stream.Length, hash));
            }
            file.Delete();
        }

        if (!expected.SetEquals(partitions.Keys))
            throw new InvalidDataException($"{label}: unpacked files do not match the dynamic partition table.");

        if (raw != source)
            File.Delete(raw);
        return new Image(source, format, metadata, partitions);
    }

    string FindTool(params string[] names)
    {
        foreach (var name in names)
        {
            var tool = Path.Combine(toolDirectory, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
            if (File.Exists(tool))
                return tool;
        }

        throw new FileNotFoundException($"Missing {string.Join(" or ", names)} in {toolDirectory}");
    }

    async Task<string> Run(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        cancellation.Token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {executable}");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var onCancel = cancellation.Token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        await process.WaitForExitAsync();
        var stderr = await error;
        cancellation.Token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new IOException($"{Path.GetFileName(executable)} exited with {process.ExitCode}: {stderr.Trim()}");
        return await output;
    }
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Comparison cancelled.");
    return 130;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.Message);
    return 2;
}

static bool IsSlot(string[] arguments, int index) =>
    arguments.Length <= index || uint.TryParse(arguments[index], NumberStyles.None, CultureInfo.InvariantCulture, out _);

static async Task<SuperMetadata> InspectImage(string source, uint slot, CancellationToken token)
{
    var kind = await ImageProbe.IdentifyFileAsync(source, token);
    if (kind == ImageKind.Super)
    {
        await using var image = File.OpenRead(source);
        return SuperMetadataReader.Read(image, slot);
    }
    if (kind != ImageKind.Sparse)
        throw new InvalidDataException($"Expected a RAW or Sparse super image, found {kind}.");

    var work = Directory.CreateTempSubdirectory("romforge-inspect-");
    try
    {
        var raw = Path.Combine(work.FullName, "super.raw.img");
        SparseConverter.ExpandFile(source, raw, new DriveInfo(work.FullName).AvailableFreeSpace, token);
        await using var image = File.OpenRead(raw);
        return SuperMetadataReader.Read(image, slot);
    }
    finally
    {
        work.Delete(recursive: true);
    }
}

record Partition(long Bytes, string Sha256);
record Image(string Path, string Format, string Metadata, SortedDictionary<string, Partition> Partitions);

