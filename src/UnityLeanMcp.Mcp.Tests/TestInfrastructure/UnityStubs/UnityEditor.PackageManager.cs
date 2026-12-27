using System;

namespace UnityEditor.PackageManager
{
    public class PackageInfo
    {
        public string resolvedPath { get; set; } = string.Empty;
        public static Func<PackageInfo[]>? GetAllRegisteredPackagesFunc;
        public static PackageInfo[] GetAllRegisteredPackages() => GetAllRegisteredPackagesFunc?.Invoke() ?? System.Array.Empty<PackageInfo>();
        public static Func<System.Reflection.Assembly, PackageInfo?>? FindForAssemblyFunc;
        public static PackageInfo? FindForAssembly(System.Reflection.Assembly assembly) => FindForAssemblyFunc?.Invoke(assembly);
    }
}
