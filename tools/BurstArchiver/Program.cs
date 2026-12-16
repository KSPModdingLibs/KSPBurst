using System;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

// Downloads a version of the com.unity.burst package from Unity's package registry and packs it into
// com.unity.burst@<version>.tar.zst.
//
// usage: BurstArchiver <version> <sha1> <output directory> <work directory>
//
// <sha1> is the tarball's "shasum" in the registry's metadata (https://packages.unity.com/com.unity.burst). We refuse
// a download that doesn't match it. The tarball is downloaded to the work directory and unpacked there, and both are
// deleted once the archive is written.
//
// The archive uses "package/<relative path>" entry names, like Unity's own tarballs. It leaves out the encrypted
// console-only files and every LLVM backend older than the newest one, which is the one the compiler uses by default.
//
// We compress with zstd level 18 and a 512 MiB window. Every LLVM binary for one OS shares a lot of code with the
// others, so the window has to reach across most of the package. Unpacking needs memory for the window, outside Mono's
// heap. Higher levels are only a few percent smaller and take much longer.

const string RegistryUrl = "https://download.packages.unity.com/com.unity.burst/-/";
const string Extension = ".tar.zst";
const int Level = 18;
const int WindowLog = 29; // 512 MiB

if (args.Length != 4)
{
    Console.Error.WriteLine("usage: BurstArchiver <version> <sha1> <output directory> <work directory>");
    return 2;
}

string version = args[0];
string sha1 = args[1].ToLowerInvariant();
string outputDir = Path.GetFullPath(args[2]);
string workDir = Path.GetFullPath(args[3]);
string packageName = $"com.unity.burst@{version}";
string archivePath = Path.Combine(outputDir, packageName + Extension);

Directory.CreateDirectory(outputDir);
Directory.CreateDirectory(workDir);
var timer = Stopwatch.StartNew();

string tarball = Path.Combine(workDir, $"com.unity.burst-{version}.tgz");
await Download(RegistryUrl + Path.GetFileName(tarball), tarball, sha1);

// Unpack the tarball first rather than repacking it as we read it, so that we can sort the files. Files that are next
// to each other compress better when they are alike, and sorting puts the builds of each tool for one OS together.
string unpacked = Path.Combine(workDir, packageName);
if (Directory.Exists(unpacked))
    Directory.Delete(unpacked, recursive: true);
Directory.CreateDirectory(unpacked);
Console.WriteLine($"BurstArchiver: unpacking {Path.GetFileName(tarball)}");
using (var input = File.OpenRead(tarball))
using (var gzip = new GZipStream(input, CompressionMode.Decompress))
    TarFile.ExtractToDirectory(gzip, unpacked, overwriteFiles: true);

string source = Path.Combine(unpacked, "package");
string[] files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
Array.Sort(files, StringComparer.Ordinal);

// The compiler uses the newest LLVM backend in the package unless it is told otherwise, and KSPBurst never tells it
// otherwise. The older backends are only dead weight.
int newestLlvm = -1;
foreach (string file in files)
    newestLlvm = Math.Max(newestLlvm, LlvmBackendVersion(Path.GetFileName(file)));

Console.WriteLine($"BurstArchiver: creating {Path.GetFileName(archivePath)}");

// Write to a temporary file first, so that a build that stops part way doesn't leave a broken archive behind that
// later builds would skip over.
string tempPath = archivePath + ".tmp";
try
{
    var options = new ZstandardCompressionOptions
    {
        Quality = Level,
        WindowLog2 = WindowLog,
        EnableLongDistanceMatching = true,
        AppendChecksum = true,
    };

    using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
    using (var zstd = new ZstandardStream(output, options, leaveOpen: true))
    // GNU format, because SharpCompress, which unpacks this in KSP, reads PAX extended headers as if they were files.
    using (var tar = new TarWriter(zstd, TarEntryFormat.Gnu, leaveOpen: true))
    {
        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            int llvm = LlvmBackendVersion(name);
            if (IsConsoleOnly(name) || (llvm >= 0 && llvm < newestLlvm))
            {
                Console.WriteLine($"BurstArchiver: leaving out {name}");
                continue;
            }

            string relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            tar.WriteEntry(file, "package/" + relative);
        }
    }

    File.Move(tempPath, archivePath, overwrite: true);
}
finally
{
    if (File.Exists(tempPath))
        File.Delete(tempPath);
}

Directory.Delete(unpacked, recursive: true);
File.Delete(tarball);

long size = new FileInfo(archivePath).Length;
Console.WriteLine($"BurstArchiver: wrote {Path.GetFileName(archivePath)} ({size / (1024 * 1024)} MiB) in {timer.Elapsed.TotalSeconds:F0}s");
return 0;

// Downloads url to path, unless path already holds a file with the right SHA-1. A download with the wrong SHA-1 is an
// error, because then the registry serves something other than what we expect.
static async System.Threading.Tasks.Task Download(string url, string path, string sha1)
{
    if (File.Exists(path) && Sha1Of(path) == sha1)
        return;

    Console.WriteLine($"BurstArchiver: downloading {url}");
    string tempPath = path + ".tmp";
    using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
    using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
    {
        response.EnsureSuccessStatusCode();
        using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        await response.Content.CopyToAsync(output);
    }

    string actual = Sha1Of(tempPath);
    if (actual != sha1)
    {
        File.Delete(tempPath);
        throw new InvalidDataException($"{url} has SHA-1 {actual}, but we expect {sha1}");
    }

    File.Move(tempPath, path, overwrite: true);
}

static string Sha1Of(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexStringLower(SHA1.HashData(stream));
}

// The LLVM version of a backend library such as burst-llvm-12.dll, libburst-llvm-23.so or burst-llvm-23-arm64.dll, or
// -1 if the file isn't one.
static int LlvmBackendVersion(string name)
{
    Match match = Regex.Match(name, @"^(lib)?burst-llvm-(\d+)(-[a-z0-9]+)?\.(dll|so|dylib)$");
    return match.Success ? int.Parse(match.Groups[2].Value) : -1;
}

// Unity encrypts the parts of the compiler that target consoles, and only the console platform modules have the keys.
// Those are the burst-llvm-<16 hex digits>_<LLVM version>.dll backends and the files whose whole name is 16 hex digits.
// The compiler only opens them when it builds for a console.
static bool IsConsoleOnly(string name)
{
    return Regex.IsMatch(name, @"^burst-llvm-[0-9A-F]{16}_\d+\.dll$") || Regex.IsMatch(name, @"^[0-9A-F]{16}$");
}
