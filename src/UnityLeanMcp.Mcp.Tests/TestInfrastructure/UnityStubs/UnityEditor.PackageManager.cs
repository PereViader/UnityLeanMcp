using System;

namespace UnityEditor.PackageManager
{
    public class PackageInfo
    {
        public string resolvedPath { get; set; } = string.Empty;
        public static Func<PackageInfo[]>? GetAllRegisteredPackagesFunc;
        public static PackageInfo[] GetAllRegisteredPackages() => GetAllRegisteredPackagesFunc?.Invoke() ?? System.Array.Empty<PackageInfo>();
    }
}
