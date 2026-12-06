using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Resolves the only supported checkpoint catalog for one platform save
    /// account. A missing child is a valid read result (it means there are no
    /// materialized slots); this method never creates storage.
    /// </summary>
    internal static class CheckpointNativeMaterializationCatalogRoot
    {
        internal const string DirectoryName = "gkcoop_checkpoints";

        internal static bool TryResolve(string nativeSaveFolder, out string catalogRoot)
        {
            catalogRoot = null;
            if (string.IsNullOrWhiteSpace(nativeSaveFolder) ||
                nativeSaveFolder.IndexOf('\0') >= 0) return false;

            try
            {
                string folder = Path.GetFullPath(nativeSaveFolder);
                string root = Path.GetPathRoot(folder);
                string normalizedFolder = TrimEndingSeparator(folder, root);
                DirectoryInfo nativeDirectory = new DirectoryInfo(normalizedFolder);
                if (!nativeDirectory.Exists || HasUnsafeAncestor(nativeDirectory))
                    return false;

                string candidate = Path.GetFullPath(Path.Combine(
                    normalizedFolder, DirectoryName));
                string parent = Path.GetDirectoryName(candidate);
                if (!SamePath(normalizedFolder, parent) ||
                    !string.Equals(Path.GetFileName(candidate), DirectoryName,
                        StringComparison.Ordinal)) return false;

                if (PathEntryExists(candidate))
                {
                    FileAttributes attributes = File.GetAttributes(candidate);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                            FileAttributes.Device)) != FileAttributes.Directory ||
                        !Directory.Exists(candidate)) return false;
                }

                catalogRoot = candidate;
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (Exception) { return false; }
        }

        /// <summary>Resolves a callback only while the platform save folder is unchanged.</summary>
        internal static bool TryResolveCapturedFolder(string capturedNativeSaveFolder,
            string currentNativeSaveFolder, out string catalogRoot)
        {
            catalogRoot = null;
            if (!TryResolve(capturedNativeSaveFolder, out string capturedRoot) ||
                !TryResolve(currentNativeSaveFolder, out string currentRoot) ||
                !SamePath(capturedRoot, currentRoot)) return false;
            catalogRoot = capturedRoot;
            return true;
        }

        internal static bool IsForNativeFolder(string catalogRoot,
            string nativeSaveFolder)
        {
            return TryResolve(nativeSaveFolder, out string expected) &&
                SamePath(expected, catalogRoot);
        }

        private static bool HasUnsafeAncestor(DirectoryInfo directory)
        {
            for (DirectoryInfo current = directory; current != null; current = current.Parent)
            {
                FileAttributes attributes = File.GetAttributes(current.FullName);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return true;
            }
            return false;
        }

        private static bool PathEntryExists(string path)
        {
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (Exception) { return true; }
        }

        private static string TrimEndingSeparator(string path, string root)
        {
            int end = path.Length;
            int minimum = root == null ? 0 : root.Length;
            while (end > minimum && (path[end - 1] == Path.DirectorySeparatorChar ||
                    path[end - 1] == Path.AltDirectorySeparatorChar)) end--;
            return end == path.Length ? path : path.Substring(0, end);
        }

        private static bool SamePath(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(left.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar),
                right.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar), comparison);
        }
    }
}
