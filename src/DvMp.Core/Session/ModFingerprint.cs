using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace DvMp.Core.Session
{
    /// <summary>Stable across install locations. Only the digest goes on the wire.</summary>
    public static class ModFingerprint
    {
        public const string Unreadable = "!unreadable";

        // Mapify and CCL ship extensionless Unity bundles. Keep player settings, logs,
        // textures, translations and generated caches out of the comparison.
        private static bool Required(string name)
        {
            var file = Path.GetFileName(name);
            return file.EndsWith(".dll", StringComparison.Ordinal)
                || file.EndsWith(".bundle", StringComparison.Ordinal)
                || file.EndsWith(".assetbundle", StringComparison.Ordinal)
                || file.EndsWith("_bundle", StringComparison.Ordinal)
                || file == "mapinfo" || file == "mapinfo.json" || file == "scenes"
                || file.StartsWith("assets_", StringComparison.Ordinal)
                || file.StartsWith("terraindata_", StringComparison.Ordinal)
                || file == "switch-books.json"
                || (name.StartsWith("maps/", StringComparison.Ordinal) && file.EndsWith(".json", StringComparison.Ordinal));
        }

        public static string Compute(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
                throw new ArgumentException("Missing mod folder", nameof(folder));
            var root = Path.GetFullPath(folder);
            var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(path => (path, name: path.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/').ToLowerInvariant()))
                .Where(f => Required(f.name)).OrderBy(f => f.name, StringComparer.Ordinal);
            using (var sha = SHA256.Create())
            using (var content = SHA256.Create())
            {
                var buffer = new byte[128 * 1024];
                string previous = null;
                foreach (var file in files)
                {
                    if (previous == file.name)
                        throw new IOException("Duplicate case-insensitive mod path: " + file.name);
                    previous = file.name;
                    var name = Encoding.UTF8.GetBytes(file.name + "\0");
                    sha.TransformBlock(name, 0, name.Length, null, 0);
                    using (var stream = new FileStream(file.path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan))
                    {
                        content.Initialize();
                        int n;
                        while ((n = stream.Read(buffer, 0, buffer.Length)) != 0)
                            content.TransformBlock(buffer, 0, n, null, 0);
                        content.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        var digest = content.Hash;
                        sha.TransformBlock(digest, 0, digest.Length, null, 0);
                    }
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return string.Concat(sha.Hash.Take(16).Select(b => b.ToString("x2")));
            }
        }
    }
}
