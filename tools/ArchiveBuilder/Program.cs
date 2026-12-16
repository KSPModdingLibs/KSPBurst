using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DotMake.CommandLine;
using ZstdSharp;
using ZstdSharp.Unsafe;

return await Cli.RunAsync<Command>(args);

[CliCommand(Description = "Download and package burst compiler archives")]
public sealed partial class Command
{
    const string RegistryUrl = "https://download.packages.unity.com/com.unity.burst/-/";

    [CliArgument(Description = "Burst Compiler Version", Required = true)]
    public string Version { get; set; } = "";

    [CliArgument(Description = "Output Directory", Required = true)]
    public string Output { get; set; } = "";

    [CliArgument(Description = "Cache Directory", Required = true)]
    public string CacheDir { get; set; } = "";

    public async Task RunAsync()
    {
        var outputDir = Path.GetFullPath(Output);
        var cacheDir = Path.GetFullPath(CacheDir);
        var packageName = $"com.unity.burst@{Version}";
        var archivePath = Path.Combine(outputDir, $"{packageName}.tar.zst");

        Directory.CreateDirectory(outputDir);
        Directory.CreateDirectory(cacheDir);

        Console.WriteLine($"Downloading com.unity.burst-{Version}.tgz");

        var tarball = Path.Combine(cacheDir, $"com.unity.burst-{Version}.tgz");
        await Download($"{RegistryUrl}{Path.GetFileName(tarball)}", tarball);

        string unpacked = Path.Combine(cacheDir, packageName);
        if (Directory.Exists(unpacked))
            Directory.Delete(unpacked, recursive: true);
        Directory.CreateDirectory(unpacked);
        using var uguard = new DirectoryDeleteGuard(unpacked);

        Console.WriteLine($"Unpacking com.unity.burst-{Version}.tgz");
        using (var input = File.OpenRead(tarball))
        using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(gzip, unpacked, overwriteFiles: true);

        var source = Path.Combine(unpacked, "package");
        var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.Ordinal);

        var llvmVersion = files
            .Select(file => LlvmBackendVersion(Path.GetFileName(file)))
            .OfType<int>()
            .Max();

        string tempPath = $"{archivePath}.tmp";
        using var tpguard = new FileDeleteGuard(tempPath);

        Console.WriteLine($"Compressing com.unity.burst-{Version}.tar.zst");
        var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var zstd = new CompressionStream(output, level: 19, leaveOpen: false);
        zstd.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, 29); // 512 MB
        zstd.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        zstd.SetParameter(ZSTD_cParameter.ZSTD_c_nbWorkers, Environment.ProcessorCount);

        // Each worker compresses its own part of the archive and sees little of what came before it. Only long distance
        // matching covers the whole window, so it has to find most of the code that the LLVM binaries share. A bigger
        // table and shorter matches than the defaults make the archive about 6% smaller.
        zstd.SetParameter(ZSTD_cParameter.ZSTD_c_enableLongDistanceMatching, 1);
        zstd.SetParameter(ZSTD_cParameter.ZSTD_c_ldmHashLog, 27);
        zstd.SetParameter(ZSTD_cParameter.ZSTD_c_ldmMinMatch, 16);

        using (var tar = new TarWriter(zstd, TarEntryFormat.Gnu))
        {
            foreach (string file in files)
            {
                var name = Path.GetFileName(file);
                if (IsConsoleOnly(name))
                    continue;

                if (LlvmBackendVersion(name) is int llvm && llvm < llvmVersion)
                    continue;

                string relative = Path.GetRelativePath(source, file).Replace('\\', '/');
                await tar.WriteEntryAsync(file, $"package/{relative}");
            }
        }

        File.Move(tempPath, archivePath, overwrite: true);
    }

    static async Task Download(string url, string path)
    {
        if (File.Exists(path))
            return;

        var temp = $"{path}.tmp";
        using var fguard = new FileDeleteGuard(temp);
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            await response.Content.CopyToAsync(output);

        File.Move(temp, path);
    }

    [GeneratedRegex(@"^(lib)?burst-llvm-(\d+)(-[a-z0-9]+)?\.(dll|so|dylib)$")]
    static partial Regex LlvmVersionRegex { get; }

    [GeneratedRegex(@"^(burst-llvm-[0-9A-F]{16}_\d+\.dll|[0-9A-F]{16})$")]
    static partial Regex ConsoleOnlyRegex { get; }

    static int? LlvmBackendVersion(string name)
    {
        var match = LlvmVersionRegex.Match(name);
        if (!match.Success)
            return null;

        if (!int.TryParse(match.Groups[2].Value, out int version))
            return null;
        
        return version;
    }

    static bool IsConsoleOnly(string name) => ConsoleOnlyRegex.IsMatch(name);
}

struct DirectoryDeleteGuard(string path) : IDisposable
{
    public void Dispose() => Directory.Delete(path, recursive: true);
}

struct FileDeleteGuard(string path) : IDisposable
{
    public void Dispose() => File.Delete(path);
}
