using System.Diagnostics;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace SuiteTools
{
    public static class NativeTools
    {
        /// <summary>
        /// Uses RoboCopy to copy files or directories quickly and reliably.
        /// Automatically selects optimal options for speed and completeness, and ensures destination security is inherited.
        /// Throws an exception if any file is skipped, not copied, or any warning/error occurs.
        /// </summary>
        /// <param name="source">Source file or directory path.</param>
        /// <param name="destination">Destination file or directory path.</param>
        /// <param name="copyDirectoryItself">If true and source is a directory, copies the directory itself into destination; otherwise, copies only its contents.</param>
        /// <param name="excludeDirectories">Directories to exclude (passed to RoboCopy as /XD entries).</param>
        /// <param name="excludeFiles">Files to exclude (passed to RoboCopy as /XF entries).</param>
        /// <param name="onBytesCopied">Optional callback invoked periodically with the cumulative number of bytes copied so far, measured by polling the destination path's size on disk.</param>
        /// <param name="cancellationToken">Token used to cancel the copy. If triggered, the RoboCopy process is killed immediately and an <see cref="OperationCanceledException"/> is thrown.</param>
        /// <exception cref="InvalidOperationException">Throws if RoboCopy fails, skips files, or is not found.</exception>
        /// <exception cref="OperationCanceledException">Throws if <paramref name="cancellationToken"/> is cancelled before or during the copy.</exception>
        public static void CopyWithRoboCopy(
            string source,
            string destination,
            bool copyDirectoryItself = false,
            IEnumerable<string>? excludeDirectories = null,
            IEnumerable<string>? excludeFiles = null,
            Action<long>? onBytesCopied = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(destination))
                throw new ArgumentException("Source and destination paths must be specified.");

            var roboCopyExe = "robocopy";
            string args;
            // /IM   : Include Modified files
            // /IT   : Include Tweaked files (changed attributes)
            // /IS   : Include Same files (identical files)
            // /NP   : No Progress - don't display percentage copied
            // /NDL  : No Directory List - don't log directory names
            // /NC   : No Class - don't log file classes
            // /BYTES: Print sizes in bytes
            // /NJH  : No Job Header
            // /NJS  : No Job Summary
            // /TEE  : Output to console window and log file
            // /R:10 : Retry 10 times on failed copies
            // /W:20 : Wait 20 seconds between retries
            // /MT:n : Multithreaded copy with n threads (default 8, max 128)
            int threads = Environment.ProcessorCount;
            string copyFlags = $"/im /it /is /NP /NDL /NC /BYTES /NJH /NJS /tee /R:10 /W:20 /MT:{threads}";

            static string QuoteRoboCopyArg(string value)
            {
                if (string.IsNullOrWhiteSpace(value))
                    throw new ArgumentException("Exclude values cannot be null/empty.", nameof(value));
                if (value.Contains('"'))
                    throw new ArgumentException("Exclude values cannot contain double quotes (\").", nameof(value));

                return $"\"{value.Trim()}\"";
            }

            // A trailing backslash before the closing quote (e.g. "C:\Folder\") escapes the quote and merges
            // the source and destination into one argument, so double any trailing backslashes.
            static string QuotePath(string path)
            {
                int trailing = path.Length - path.TrimEnd('\\').Length;
                return $"\"{path}{new string('\\', trailing)}\"";
            }

            static string BuildExcludeFlags(IEnumerable<string>? dirs, IEnumerable<string>? files)
            {
                List<string>? parts = null;

                if (dirs != null)
                {
                    var addedXd = false;
                    foreach (var dir in dirs)
                    {
                        if (string.IsNullOrWhiteSpace(dir))
                            continue;

                        parts ??= new List<string>();
                        if (!addedXd)
                        {
                            parts.Add("/XD");
                            addedXd = true;
                        }
                        parts.Add(QuoteRoboCopyArg(dir));
                    }
                }

                if (files != null)
                {
                    var addedXf = false;
                    foreach (var file in files)
                    {
                        if (string.IsNullOrWhiteSpace(file))
                            continue;

                        parts ??= new List<string>();
                        if (!addedXf)
                        {
                            parts.Add("/XF");
                            addedXf = true;
                        }
                        parts.Add(QuoteRoboCopyArg(file));
                    }
                }

                return parts == null || parts.Count == 0 ? string.Empty : " " + string.Join(' ', parts);
            }

            copyFlags += BuildExcludeFlags(excludeDirectories, excludeFiles);
            if (!File.Exists(source))
            {
                // This is a directory
                copyFlags = "/E " + copyFlags;
            }

            if (File.Exists(source))
            {
                var fileName = Path.GetFileName(source);
                var sourceDir = Path.GetDirectoryName(source)!;
                // Ensure destination directory exists
                if (!Directory.Exists(destination))
                {
                    Directory.CreateDirectory(destination);
                }
                args = $"{QuotePath(sourceDir)} {QuotePath(destination)} \"{fileName}\" {copyFlags}";
            }
            else if (Directory.Exists(source))
            {
                string src = source;
                string dest = destination;
                // Ensure destination directory exists
                if (!Directory.Exists(dest))
                {
                    Directory.CreateDirectory(dest);
                }
                if (!copyDirectoryItself)
                {
                    args = $"{QuotePath(src)} {QuotePath(dest)} {copyFlags}";
                }
                else
                {
                    var parent = Path.GetDirectoryName(src.TrimEnd(Path.DirectorySeparatorChar))!;
                    var dirName = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar));
                    args = $"{QuotePath(parent)} {QuotePath(dest)} \"{dirName}\" {copyFlags}";
                }
            }
            else
            {
                throw new FileNotFoundException($"Source path '{source}' does not exist.");
            }

            var psi = new ProcessStartInfo
            {
                FileName = roboCopyExe,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null)
                throw new InvalidOperationException("Failed to start RoboCopy process.");

            // Drain both streams while robocopy runs; otherwise a large file list fills the pipe and it blocks forever.
            var stdOutTask = process.StandardOutput.ReadToEndAsync();
            var stdErrTask = process.StandardError.ReadToEndAsync();

            using var cancellationRegistration = cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Process already exited between the HasExited check and Kill.
                }
            });

            using var progressCts = onBytesCopied != null ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
            Task? progressTask = null;
            if (onBytesCopied != null)
            {
                progressTask = Task.Run(async () =>
                {
                    while (!process.HasExited)
                    {
                        try
                        {
                            onBytesCopied(GetPathSizeOnDisk(destination));
                        }
                        catch
                        {
                            // Best-effort progress reporting; never let it take down the copy.
                        }

                        try
                        {
                            await Task.Delay(500, progressCts!.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                });
            }

            try
            {
                process.WaitForExit();
            }
            finally
            {
                progressCts?.Cancel();
                progressTask?.Wait();
            }

            string output = stdOutTask.GetAwaiter().GetResult();
            string error = stdErrTask.GetAwaiter().GetResult();

            cancellationToken.ThrowIfCancellationRequested();

            if (onBytesCopied != null)
            {
                onBytesCopied(GetPathSizeOnDisk(destination));
            }

            if (process.ExitCode > 7)
            {
                throw new InvalidOperationException($"RoboCopy did not copy all files successfully. Exit code: {process.ExitCode}. Output: {output}. Error: {error}");
            }
        }

        /// <summary>
        /// Computes the total size in bytes of a file, or the sum of all files within a directory (recursively).
        /// Returns 0 if the path does not exist. Files that cannot be accessed while enumerating (e.g. still being
        /// written to by another process) are skipped rather than failing the whole calculation.
        /// </summary>
        /// <param name="path">A file or directory path.</param>
        public static long GetPathSizeOnDisk(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return 0;

            if (File.Exists(path))
            {
                try
                {
                    return new FileInfo(path).Length;
                }
                catch (IOException)
                {
                    return 0;
                }
                catch (UnauthorizedAccessException)
                {
                    return 0;
                }
            }

            if (!Directory.Exists(path))
                return 0;

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    // File may have been deleted or is mid-write; skip it.
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip inaccessible files rather than failing the whole calculation.
                }
            }

            return total;
        }
    }
}
