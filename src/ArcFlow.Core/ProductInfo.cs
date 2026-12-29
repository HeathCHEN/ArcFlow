using System.Reflection;

namespace ArcFlow.Core
{
    public static class ProductInfo
    {
        // The legacy INI revision must not change when a release is tagged.
        public const int ConfigRevision = 174;
        public static readonly string Release = ReadVersion();

        private static string ReadVersion()
        {
            var entry = Assembly.GetEntryAssembly();
            var version = entry == null ? null : entry.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            return (version ?? typeof(ProductInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()).InformationalVersion;
        }
    }
}
