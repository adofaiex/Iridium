using System;

namespace Iridium
{
    public enum VersionType
    {
        Hotfix,
        Release,
        Beta,
        Snapshot,
        Prerelease
    }

    public static class VersionManager
    {
        public static VersionType Type => VersionType.Snapshot;
        public const int MinorVersion = 3;

        public static string GetFullVersionString()
        {
            string baseVersion = BuildInfo.ModVersion;
            string adofaiSuffix = $"+adofai_{BuildInfo.AdofaiVersion}";
            if (Type == VersionType.Release)
            {
                return $"{baseVersion}{adofaiSuffix}";
            }
            return $"{baseVersion}_{Type.ToString().ToLower()}{MinorVersion}{adofaiSuffix}";
        }

        public static string GetDisplayVersionString()
        {
            string baseVersion = BuildInfo.ModVersion;
            if (Type == VersionType.Release)
                return $"v{baseVersion} ({BuildInfo.AdofaiVersion})";
            return $"v{baseVersion} · {Type.ToString().ToLower()}{MinorVersion} ({BuildInfo.AdofaiVersion})";
        }
    }
}
