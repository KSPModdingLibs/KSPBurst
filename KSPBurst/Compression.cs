using System;
using System.Collections.Generic;
using System.IO;
using JetBrains.Annotations;
using SharpCompress.Common;
using SharpCompress.Compressors.ZStandard;
using SharpCompress.Compressors.ZStandard.Unsafe;
using SharpCompress.IO;
using SharpCompress.Readers;
using SharpCompress.Readers.Tar;
using UniLinq;

// ReSharper disable MemberCanBePrivate.Global

namespace KSPBurst
{
    public static class Compression
    {
        public const string ArchiveInfoFile = "." + PathUtil.ModName;

        // The archives we can unpack a compiler from. We ship .tar.zst, and Unity's own package downloads are .tgz.
        [NotNull] public static readonly string[] ArchiveExtensions = {".tar.zst", ".zip", ".tgz", ".tar.gz"};

        // The largest zstd window we accept, as a power of two. This is 2 GiB, the most that zstd allows. Without it the
        // decoder refuses windows over 128 MiB, and our own archives use 512 MiB. The window is allocated outside Mono's
        // heap and freed as soon as the archive is unpacked.
        private const int MaxZstdWindowLog = 31;

        private const int BufferSize = 1 << 16;

        public static bool IsArchive([NotNull] string filename)
        {
            if (filename is null) throw new ArgumentNullException(nameof(filename));

            return ArchiveExtensions.Any(
                extension => filename.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
        }

        // Returns the file name without its archive extension, e.g. com.unity.burst@1.7.4 for
        // com.unity.burst@1.7.4.tar.zst. Path.GetFileNameWithoutExtension would leave the ".tar" behind.
        [NotNull]
        public static string RemoveArchiveExtension([NotNull] string filename)
        {
            if (filename is null) throw new ArgumentNullException(nameof(filename));

            foreach (string extension in ArchiveExtensions)
                if (filename.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    return filename.Substring(0, filename.Length - extension.Length);

            return filename;
        }

        public static void ExtractArchive([NotNull] string archivePath, [NotNull] string destination,
            [NotNull] string infoFilename = ArchiveInfoFile)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
                throw new ArgumentException("Value cannot be null or whitespace.", nameof(archivePath));
            if (string.IsNullOrWhiteSpace(destination))
                throw new ArgumentException("Value cannot be null or whitespace.", nameof(destination));
            if (string.IsNullOrWhiteSpace(infoFilename))
                throw new ArgumentException("Value cannot be null or whitespace.", nameof(infoFilename));
            if (Directory.Exists(destination))
                throw new IOException($"{destination} already exists");

            List<string> files = new();
            HashSet<string> directories = new();
            string infoFilePath = Path.Combine(destination, infoFilename);

            try
            {
                Directory.CreateDirectory(destination);

                // Read the archive as a stream. Loading it into memory first would grow Mono's heap by the size of the
                // archive, and Mono never gives that memory back.
                using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize);
                using Stream zstd = archivePath.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase)
                    ? OpenZstd(file)
                    : null;
                using IReader reader = zstd is null
                    ? ReaderFactory.Open(file, new ReaderOptions())
                    : TarReader.Open(zstd, new ReaderOptions());

                var options = new ExtractionOptions {ExtractFullPath = true, Overwrite = true};
                while (reader.MoveToNextEntry())
                {
                    IEntry entry = reader.Entry;
                    if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key))
                        continue;

                    // Record the file first, so that it gets removed if writing it fails part way.
                    files.Add(entry.Key);
                    string entryDir = Path.GetDirectoryName(entry.Key);
                    if (!string.IsNullOrEmpty(entryDir)) directories.Add(entryDir);

                    reader.WriteEntryToDirectory(destination, options);
                }

                // use reversed directories to put child directories higher, seems to work at least for burst package
                files.AddRange(directories.Reverse());
                WriteFileList(infoFilePath, files);
            }
            catch
            {
                // remove extracted files
                if (File.Exists(infoFilePath)) File.Delete(infoFilePath);
                RemoveFiles(destination, files);
                RemoveFiles(destination, directories.Reverse());

                throw;
            }
        }

        // Opens the tar stream inside a .tar.zst file. Disposing the result also frees the zstd window, but leaves the
        // file open. We open the decoder ourselves because SharpCompress can't be told to accept a window over 128 MiB
        // when it detects the format by itself.
        [NotNull]
        private static Stream OpenZstd([NotNull] Stream file)
        {
            var decompressor = new Decompressor();
            decompressor.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, MaxZstdWindowLog);
            var zstd = new DecompressionStream(file, decompressor, BufferSize, checkEndOfStream: true,
                preserveDecompressor: false, leaveOpen: true);

            // TarReader reads the start of the stream to check the format and then seeks back, which needs a buffer.
            return SharpCompressStream.Create(zstd, leaveOpen: false, throwOnDispose: false, bufferSize: BufferSize,
                forceBuffer: true);
        }

        public static List<string> CleanOldFiles([NotNull] string directory,
            [NotNull] string infoFilename = ArchiveInfoFile)
        {
            if (string.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("Value cannot be null or whitespace.", nameof(directory));
            if (string.IsNullOrWhiteSpace(infoFilename))
                throw new ArgumentException("Value cannot be null or whitespace.", nameof(infoFilename));

            List<string> cleaned = [];
            foreach (string infoFile in PathUtil.Glob(directory, $"**/{infoFilename}"))
            {
                string dirname = Path.GetDirectoryName(infoFile);
                if (dirname is null) continue;

                cleaned.Add(dirname);

                try
                {
                    Directory.Delete(dirname, recursive: true);
                }
                catch (Exception e)
                {
                    KSPBurst.LogError($"[KSPBurst] Failed to delete {dirname}");
                    KSPBurst.LogException(e);
                }
            }

            return cleaned;
        }

        // ReSharper disable once ReturnTypeCanBeEnumerable.Local
        [NotNull]
        private static string[] ReadFileList([NotNull] string filename)
        {
            if (string.IsNullOrWhiteSpace(filename))
                throw new ArgumentException("Value cannot be null or whitespace.", nameof(filename));

            return !File.Exists(filename) ? Array.Empty<string>() : File.ReadAllLines(filename);
        }

        private static void WriteFileList([NotNull] string filename, [NotNull] IEnumerable<string> files)
        {
            if (string.IsNullOrWhiteSpace(filename))
                throw new ArgumentException("Value cannot be null or whitespace.", nameof(filename));
            if (files is null) throw new ArgumentNullException(nameof(files));

            File.WriteAllLines(filename, files);
        }

        private static void TryDeleteDirectory([CanBeNull] string directory)
        {
            try
            {
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                    Directory.Delete(directory);
            }
            catch (IOException)
            {
                // IOException will be thrown if directory is not empty, just skip
            }
        }

        private static void RemoveFiles([NotNull] string directory, [NotNull] IEnumerable<string> files)
        {
            if (directory is null) throw new ArgumentNullException(nameof(directory));
            if (files is null) throw new ArgumentNullException(nameof(files));

            foreach (string filename in files)
            {
                string name = Path.Combine(directory, filename);
                if (File.Exists(name)) File.Delete(name);
                else if (Directory.Exists(name)) TryDeleteDirectory(name);
            }

            TryDeleteDirectory(directory);
        }
    }
}
