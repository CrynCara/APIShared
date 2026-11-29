using System;
using System.IO;
using System.Security;

namespace APIShared.Automation
{
    // Validates a screenshot destination before Unity is asked to write it. Unity writes at the end of the
    // frame and reports no failure, so every check that can fail happens here, including a real test write.
    // That leaves a one-frame window: a file someone else creates at the path before Unity writes may be
    // overwritten. The public documentation tells callers to use a path only their run writes.
    internal static class ScreenshotTarget
    {
        internal static bool TryPrepare(string path, out string fullPath, out string reason) =>
            TryPrepare(path, ProbeWrite, out fullPath, out reason);

        // probe creates and removes a file in the directory, throwing when that is not possible.
        // Never throws: unexpected failures, including an unexpected probe failure, become a refusal.
        internal static bool TryPrepare(string path, Action<string> probe, out string fullPath, out string reason)
        {
            try { return Check(path, probe, out fullPath, out reason); }
            catch (Exception error)
            {
                fullPath = null;
                reason = "The screenshot path check failed: " + error.GetType().Name + ": " + error.Message;
                return false;
            }
        }

        private static bool Check(string path, Action<string> probe, out string fullPath, out string reason)
        {
            fullPath = null;
            if (string.IsNullOrWhiteSpace(path)) { reason = "A screenshot path is required."; return false; }
            if (IsDevicePath(path))
            {
                reason = @"Device and extended-length paths (\\.\, \\?\) are not accepted: " + path;
                return false;
            }
            if (!IsFullyQualified(path))
            {
                reason = "The screenshot path must be absolute, for example C:\\Tests\\shot.png: " + path;
                return false;
            }
            string candidate;
            try { candidate = Path.GetFullPath(path); }
            catch (Exception error) when (error is ArgumentException || error is NotSupportedException ||
                error is PathTooLongException || error is SecurityException)
            {
                reason = "The screenshot path is invalid: " + error.Message;
                return false;
            }
            if (!string.Equals(Path.GetExtension(candidate), ".png", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Unity writes PNG screenshots; use a .png file name: " + candidate;
                return false;
            }
            string directory = Path.GetDirectoryName(candidate);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                reason = "The screenshot directory does not exist: " + directory;
                return false;
            }
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                reason = "The screenshot path already exists; choose a new file name: " + candidate;
                return false;
            }
            try { probe(directory); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is SecurityException)
            {
                reason = "The screenshot directory is not writable: " + error.Message;
                return false;
            }
            fullPath = candidate;
            reason = string.Empty;
            return true;
        }

        // Drive-qualified (C:\...) or UNC (\\server\share\...). Rooted but drive- or root-relative forms such as
        // \shot.png or C:shot.png depend on process state and are refused.
        private static bool IsFullyQualified(string path)
        {
            if (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && IsSeparator(path[2])) return true;
            return path.Length >= 3 && IsSeparator(path[0]) && IsSeparator(path[1]) && !IsSeparator(path[2]);
        }

        private static bool IsSeparator(char c) => c == '\\' || c == '/';

        // \\.\ (device namespace) and \\?\ (extended-length, skips normalization), with either separator.
        private static bool IsDevicePath(string path) =>
            path.Length >= 4 && IsSeparator(path[0]) && IsSeparator(path[1]) &&
            (path[2] == '.' || path[2] == '?') && IsSeparator(path[3]);

        private static void ProbeWrite(string directory)
        {
            string probe = Path.Combine(directory, ".apishared-screenshot-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
        }
    }
}
