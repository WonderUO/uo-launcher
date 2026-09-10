using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace UOLauncher
{
    public static class ManifestGenerator
    {
        public static void Run(string[] args)
        {
            string targetDir = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
            string outputPath = Path.Combine(targetDir, "manifest.json");

            Console.WriteLine("Generando manifest.json para: " + targetDir);
            Console.WriteLine();

            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"version\": \"1.0.0\",");
            sb.AppendLine("  \"files\": {");

            bool first = true;
            var gitDir = Path.Combine(targetDir, ".git");
            foreach (string file in Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories))
            {
                if (file.IndexOf("\\.git" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (string.Equals(file, gitDir, StringComparison.OrdinalIgnoreCase)) continue;

                string name = Path.GetFileName(file);
                if (string.Equals(name, "manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(name, "settings.json", StringComparison.OrdinalIgnoreCase)) continue;

                // Ruta relativa con separador '/' para URLs raw de GitHub (ej: Digital/Britain1.mp3)
                string rel = file.Substring(targetDir.TrimEnd('\\', '/').Length + 1).Replace('\\', '/');
                string hash = HashFile(file);
                long size = new FileInfo(file).Length;

                if (!first) sb.AppendLine(",");
                first = false;

                sb.Append("    \"").Append(rel).Append("\": { ");
                sb.Append("\"size\": ").Append(size).Append(", ");
                sb.Append("\"hash\": \"").Append(hash).Append("\"");
                sb.Append(" }");

                Console.WriteLine("{0,-40} {1,10} bytes  {2}", rel, size, hash.Substring(0, 16) + "...");
            }

            sb.AppendLine();
            sb.AppendLine("  }");
            sb.AppendLine("}");

            File.WriteAllText(outputPath, sb.ToString());
            Console.WriteLine();
            Console.WriteLine("Manifest generado: " + outputPath);
        }

        private static string HashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(64);
                foreach (byte b in hash)
                    sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
