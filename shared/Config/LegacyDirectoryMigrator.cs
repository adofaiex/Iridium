using System;
using System.IO;

namespace Iridium.Config
{
    /// <summary>
    /// Renames legacy PascalCase mod directories (e.g. <c>Resources</c>, <c>Config</c>)
    /// to lowercase (<c>resources</c>, <c>config</c>).
    /// On case-insensitive filesystems (Windows / default macOS), performs a two-step
    /// temp rename because a direct case-only move is a no-op or throws.
    /// On case-sensitive filesystems (Linux), moves directly when only the legacy
    /// directory exists, or recursively merges when both exist.
    /// </summary>
    public static class LegacyDirectoryMigrator
    {
        /// <summary>
        /// Ensures <paramref name="newName"/> is used instead of <paramref name="legacyName"/>
        /// under <paramref name="baseDir"/>.
        /// </summary>
        /// <param name="baseDir">Mod root directory.</param>
        /// <param name="legacyName">Exact legacy directory name (e.g. "Resources").</param>
        /// <param name="newName">Exact lowercase directory name (e.g. "resources").</param>
        /// <param name="preferLegacyOnConflict">
        /// When both exact directory names coexist (case-sensitive FS):
        /// <c>true</c> overwrites target files with legacy files (for user config);
        /// <c>false</c> keeps existing target files and only fills missing ones (for bundled resources).
        /// </param>
        /// <param name="log">Optional log callback.</param>
        public static void EnsureLowercaseDirectory(
            string baseDir,
            string legacyName,
            string newName,
            bool preferLegacyOnConflict,
            Action<string>? log = null)
        {
            if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir)) return;

            try
            {
                bool hasLegacyExact = false;
                bool hasNewExact = false;
                foreach (var entry in Directory.GetDirectories(baseDir))
                {
                    var name = Path.GetFileName(entry);
                    if (string.Equals(name, legacyName, StringComparison.Ordinal))
                        hasLegacyExact = true;
                    else if (string.Equals(name, newName, StringComparison.Ordinal))
                        hasNewExact = true;
                }

                if (!hasLegacyExact) return;

                string legacyPath = Path.Combine(baseDir, legacyName);
                string newPath = Path.Combine(baseDir, newName);

                if (!hasNewExact)
                {
                    // On Windows/macOS (case-insensitive) a direct case-only move can fail
                    // or be a no-op, so bounce through a temporary sibling name.
                    string tempPath = Path.Combine(baseDir, $"{newName}.__rename_tmp_{Guid.NewGuid():N}");
                    try
                    {
                        Directory.Move(legacyPath, tempPath);
                        Directory.Move(tempPath, newPath);
                        log?.Invoke($"[Migration] Renamed directory '{legacyName}' -> '{newName}'");
                    }
                    catch
                    {
                        if (Directory.Exists(tempPath) && !Directory.Exists(legacyPath))
                        {
                            try { Directory.Move(tempPath, legacyPath); } catch { }
                        }
                        throw;
                    }
                    return;
                }

                // Both exact names exist (case-sensitive FS such as Linux): merge recursively.
                MergeDirectory(legacyPath, newPath, preferLegacyOnConflict);
                TryDeleteEmptyDirectories(legacyPath);
                log?.Invoke($"[Migration] Merged directory '{legacyName}' -> '{newName}' (preferLegacy={preferLegacyOnConflict})");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Migration] Failed to migrate directory '{legacyName}' -> '{newName}': {ex.Message}");
            }
        }

        private static void MergeDirectory(string sourceDir, string targetDir, bool overwrite)
        {
            Directory.CreateDirectory(targetDir);

            foreach (var file in Directory.GetFiles(sourceDir))
            {
                var dest = Path.Combine(targetDir, Path.GetFileName(file));
                if (!File.Exists(dest))
                {
                    File.Move(file, dest);
                }
                else if (overwrite)
                {
                    File.Copy(file, dest, overwrite: true);
                    try { File.Delete(file); } catch { }
                }
                else
                {
                    try { File.Delete(file); } catch { }
                }
            }

            foreach (var subDir in Directory.GetDirectories(sourceDir))
            {
                var destSub = Path.Combine(targetDir, Path.GetFileName(subDir));
                MergeDirectory(subDir, destSub, overwrite);
            }
        }

        private static void TryDeleteEmptyDirectories(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var sub in Directory.GetDirectories(dir))
                TryDeleteEmptyDirectories(sub);
            if (Directory.GetFileSystemEntries(dir).Length == 0)
            {
                try { Directory.Delete(dir); } catch { }
            }
        }
    }
}
