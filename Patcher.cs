using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace UOLauncher
{
    // Estado de progreso de la actualizacion. Percent=-1 indica un mensaje
    // terminal/informativo sin barra de progreso. DownloadedMB/TotalMB en MB.
    public struct PatchProgress
    {
        public string Message;
        public int Percent;
        public long DownloadedMB;
        public long TotalMB;
    }

    // Entrada de manifest.json: tamano en bytes + hash SHA-256.
    public class ManifestEntry
    {
        public long Size;
        public string Hash;
    }

    public class Patcher
    {
        private readonly string localPath;
        private readonly Action<PatchProgress> onStatus;

        private string ghOwner;
        private string ghRepo;
        private string ghBranch;
        private string[] filesToPatch;
        private bool checking;
        private string lastCheckPath;
        private string serverIp = "uolotus.servegame.com";
        private string serverPort = "2593";

        public bool IsChecking
        {
            get { lock (this) { return checking; } }
        }

        public Patcher(string localPath, Action<PatchProgress> onStatus)
        {
            this.localPath = localPath;
            this.onStatus = onStatus;
            this.lastCheckPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lastcheck.txt");

            // .NET 4.0 no negocia TLS 1.2 por defecto y GitHub raw lo exige.
            // Sin esto toda descarga/verificacion falla con WebException SSL.
            System.Net.ServicePointManager.SecurityProtocol =
                (System.Net.SecurityProtocolType)(3072 | 768 | 192); // Tls12 | Tls11 | Tls

            LoadConfig();
        }

        // Informa un estado general sin progreso MB (Percent=-1: fin/info).
        private void Status(string message, int percent)
        {
            onStatus(new PatchProgress { Message = message, Percent = percent });
        }

        // Informa el progreso de descarga por MB: mensaje generico "actualizando
        // N% (X.X MB restantes)" sin nombres de archivo, mas los contadores.
        private void StatusMB(int percent, long doneBytes, long totalBytes)
        {
            long doneMB = doneBytes / (1024 * 1024);
            long totalMB = totalBytes / (1024 * 1024);
            long remMB = (totalBytes - doneBytes) / (1024 * 1024);

            string msg;
            if (totalBytes <= 0)
                msg = string.Format("Actualizando archivos... {0}%", percent);
            else
                msg = string.Format("Actualizando... {0}% ({1} MB restantes)", percent, remMB);
            onStatus(new PatchProgress
            {
                Message = msg,
                Percent = percent,
                DownloadedMB = doneMB,
                TotalMB = totalMB
            });
        }

        private void LoadConfig()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            if (!File.Exists(path))
            {
                filesToPatch = new[] {
                    "art.mul", "artidx.mul", "map0.mul", "map1.mul", "map2.mul", "map3.mul",
                    "statics0.mul", "staidx0.mul", "tiledata.mul", "hues.mul"
                };
                return;
            }

            string json = File.ReadAllText(path);
            string token = JsonGet(json, "GitHubOwner");
            ghOwner = token ?? "";
            string tokenRepo = JsonGet(json, "GitHubRepo");
            ghRepo = tokenRepo ?? "";
            string tokenBranch = JsonGet(json, "GitHubBranch");
            ghBranch = tokenBranch ?? "main";
            string tokenIp = JsonGet(json, "ServerIp");
            serverIp = tokenIp ?? "uolotus.servegame.com";
            string tokenPort = JsonGet(json, "ServerPort");
            serverPort = tokenPort ?? "2593";

            filesToPatch = ParseFilesArray(json);
        }

        // Lee el array "Files": [...] del appsettings.json.
        // Si no existe o esta vacio ([]), devuelve lista vacia => el patcher
        // descargara TODO lo que defina el manifest.json (cliente completo).
        private static string[] ParseFilesArray(string json)
        {
            string search = "\"Files\"";
            int s = json.IndexOf(search);
            if (s < 0) return new string[0];

            int open = json.IndexOf('[', s);
            if (open < 0) return new string[0];
            int close = json.IndexOf(']', open);
            if (close < 0) return new string[0];

            string inner = json.Substring(open + 1, close - open - 1);
            var list = new List<string>();
            foreach (string part in inner.Split(','))
            {
                string p = part.Trim().Trim('"', ' ', '\r', '\n', '\t');
                if (p.Length > 0) list.Add(p);
            }
            return list.ToArray();
        }

        public async void CheckAsync()
        {
            await Task.Run(() => Check());
        }

        private void Check()
        {
            lock (this)
            {
                if (checking) return;
                checking = true;
            }

            try
            {
                CheckInner();
            }
            finally
            {
                lock (this)
                {
                    checking = false;
                }
            }
        }

        private void CheckInner()
        {
            if (string.IsNullOrEmpty(ghOwner) || string.IsNullOrEmpty(ghRepo))
            {
                Status("GitHub repo no configurado", -1);
                return;
            }

            string manifestUrl = string.Format("https://raw.githubusercontent.com/{0}/{1}/{2}/manifest.json", ghOwner, ghRepo, ghBranch);

            try
            {
                Status("Descargando manifiesto...", 0);

                string manifestJson;
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "UOLauncher/1.0");
                    manifestJson = wc.DownloadString(manifestUrl);
                }

                var remoteFiles = ParseManifest(manifestJson);
                if (remoteFiles.Count == 0)
                {
                    Status("Manifiesto vacio o invalido", -1);
                    return;
                }

                Directory.CreateDirectory(localPath);

                // Limpieza de .tmp huerfanos de descargas interrumpidas.
                CleanupTmpFiles();

                int done = 0;
                int failed = 0;
                int total = remoteFiles.Count;
                long totalBytes = 0;
                long doneBytes = 0;

                // Pre-paso: suma los bytes de TODOS los archivos que realmente
                // hay que bajar (faltan o difieren del hash remoto). Asi el
                // progreso se calcula por MB, no por cantidad de archivos.
                foreach (var kv in remoteFiles)
                {
                    if (IsUnsafeRelativePath(kv.Key)) continue;

                    string probe = Path.Combine(localPath, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                    bool upToDate = false;
                    if (File.Exists(probe))
                    {
                        if (string.Equals(HashFile(probe), kv.Value.Hash, StringComparison.OrdinalIgnoreCase))
                            upToDate = true;
                    }
                    if (!upToDate) totalBytes += kv.Value.Size;
                }

                foreach (var kv in remoteFiles)
                {
                    string fileName = kv.Key;
                    string remoteHash = kv.Value.Hash;
                    long fileSize = kv.Value.Size;

                    // Proteccion contra path traversal (../../) aceptando subcarpetas.
                    // NO usar Path.GetInvalidFileNameChars() sobre la ruta completa:
                    // en Windows incluye '/' y rechazaria "Digital/foo.mp3" legitimo.
                    if (IsUnsafeRelativePath(fileName))
                    {
                        Status(string.Format("Ruta invalida en manifesto: {0}", fileName), -1);
                        failed++;
                        continue;
                    }

                    string localFile = Path.Combine(localPath, fileName.Replace('/', Path.DirectorySeparatorChar));
                    string localDir = Path.GetDirectoryName(localFile);
                    if (!string.IsNullOrEmpty(localDir))
                        Directory.CreateDirectory(localDir);

                    bool needsDownload = true;

                    if (File.Exists(localFile))
                    {
                        string localHash = HashFile(localFile);
                        if (string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                            needsDownload = false;
                    }

                    if (needsDownload)
                    {
                        // % = bytes descargados / bytes totales pendientes (sin
                        // nombres de archivo: la UI solo muestra "actualizando %").
                        int percent = totalBytes > 0 ? (int)((doneBytes * 100) / totalBytes) : (done * 100) / total;
                        StatusMB(percent, doneBytes, totalBytes);

                        string fileUrl = string.Format("https://raw.githubusercontent.com/{0}/{1}/{2}/{3}", ghOwner, ghRepo, ghBranch, fileName);
                        string tmpFile = localFile + ".tmp";

                        using (var wc = new WebClient())
                        {
                            wc.Headers.Add("User-Agent", "UOLauncher/1.0");
                            try
                            {
                                wc.DownloadFile(fileUrl, tmpFile);
                            }
                            catch (Exception ex)
                            {
                                Status(string.Format("Error descargando {0}: {1}", fileName, ex.Message), -1);
                                if (File.Exists(tmpFile)) File.Delete(tmpFile);
                                done++;
                                failed++;
                                continue;
                            }
                        }

                        // Verificacion de integridad post-descarga
                        if (File.Exists(tmpFile))
                        {
                            string tmpHash = HashFile(tmpFile);
                            if (!string.Equals(tmpHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                            {
                                Status(string.Format("Hash incorrecto en {0}: se descarto la descarga.", fileName), -1);
                                try { File.Delete(tmpFile); } catch { }
                                done++;
                                failed++;
                                continue;
                            }

                            try
                            {
                                if (File.Exists(localFile))
                                    File.Delete(localFile);
                                File.Move(tmpFile, localFile);
                                doneBytes += fileSize;
                            }
                            catch (Exception ex)
                            {
                                Status(string.Format("No se pudo reemplazar {0}: {1}", fileName, ex.Message), -1);
                                try { File.Delete(tmpFile); } catch { }
                                done++;
                                failed++;
                                continue;
                            }
                        }
                        else
                        {
                            Status(string.Format("Descarga fallida (sin archivo) para {0}", fileName), -1);
                            done++;
                            failed++;
                            continue;
                        }
                    }

                    done++;
                }

                // Inyecta la ruta del cliente en el settings.json de ClassicUO
                WriteUODirectorySetting();

                // Re-verifica por hash tras el parcheo: lastcheck.txt guarda el
                // estado REAL del cliente (archivos que faltan por actualizar),
                // no cuantas descargas fallaron de forma transitoria.
                int pendientes = VerifyLocal();

                // Guarda el resultado de la ultima verificacion.
                SaveLastCheck(pendientes < 0 ? failed : pendientes);

                if (pendientes == 0)
                {
                    Status(string.Format("Actualizacion completa: {0} archivos OK!", total), 100);
                }
                else
                {
                    Status(string.Format("Actualizacion con errores: {0} archivo(s) por actualizar de {1}.", pendientes, total), 100);
                }
                System.Threading.Thread.Sleep(1500);
                Status("Listo", -1);
            }
            catch (WebException)
            {
                Status("No se pudo conectar con GitHub (sin internet?)", -1);
            }
            catch (Exception ex)
            {
                Status("Error: " + ex.Message, -1);
            }
        }

        private Dictionary<string, ManifestEntry> ParseManifest(string json)
        {
            var entries = new Dictionary<string, ManifestEntry>(StringComparer.OrdinalIgnoreCase);

            // Extrae TODOS los pares (rutaRelativa -> size+hash) del manifest.
            // El manifest generado tiene formato:
            //   "path/a.mul": { "size": 123, "hash": "64hex" }
            var regex = new System.Text.RegularExpressions.Regex(
                "\"([^\"]+)\":\\s*\\{\\s*\"size\":\\s*(\\d+),\\s*\"hash\":\\s*\"([0-9a-fA-F]{64})\"",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            foreach (System.Text.RegularExpressions.Match m in regex.Matches(json))
            {
                var entry = new ManifestEntry();
                long size;
                if (long.TryParse(m.Groups[2].Value, out size))
                    entry.Size = size;
                entry.Hash = m.Groups[3].Value.ToLowerInvariant();
                entries[m.Groups[1].Value] = entry;
            }

            // Sin lista configurada -> usar todo el manifest (cliente completo mínimo).
            if (filesToPatch == null || filesToPatch.Length == 0)
                return entries;

            var result = new Dictionary<string, ManifestEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in filesToPatch)
            {
                string f = file.Trim().Trim('"', ' ');
                if (f.Length == 0) continue;

                // Prefijo de carpeta: "Digital/" -> todos los archivos bajo esa carpeta.
                if (f.EndsWith("/") || f.EndsWith("\\"))
                {
                    string folder = f.TrimEnd('/', '\\');
                    foreach (var kv in entries)
                        if (kv.Key.ToLowerInvariant().StartsWith(folder.ToLowerInvariant() + "/"))
                            result[kv.Key] = kv.Value;
                    continue;
                }

                ManifestEntry entry;
                if (entries.TryGetValue(f, out entry))
                    result[f] = entry;
            }

            return result;
        }

        // Borra restos de descargas interrumpidas (*.tmp) al arrancar el check.
        private void CleanupTmpFiles()
        {
            try
            {
                foreach (string f in Directory.GetFiles(localPath, "*.tmp", SearchOption.AllDirectories))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        // Guarda el resultado de la ultima verificacion en un archivo junto al launcher.
        private void SaveLastCheck(int failed)
        {
            try
            {
                string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                File.WriteAllText(lastCheckPath, string.Format("{0};{1}", stamp, failed));
            }
            catch { }
        }

        // Lee el resultado almacenado de la ultima verificacion ("fecha;failCount").
        // Devuelve null si no hay registro previo.
        public string GetLastCheck()
        {
            try
            {
                if (File.Exists(lastCheckPath))
                    return File.ReadAllText(lastCheckPath).Trim();
            }
            catch { }
            return null;
        }

        // Verificacion por hash de TODO lo local contra el manifest, SIN descargar.
        // Devuelve la cantidad de archivos faltantes/desactualizados (0 = todo OK),
        // o -1 si no pudo consultar el manifest (sin internet / repos no configurado).
        public int VerifyLocal()
        {
            if (string.IsNullOrEmpty(ghOwner) || string.IsNullOrEmpty(ghRepo))
                return -1;

            try
            {
                string manifestUrl = string.Format("https://raw.githubusercontent.com/{0}/{1}/{2}/manifest.json", ghOwner, ghRepo, ghBranch);
                string manifestJson;
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "UOLauncher/1.0");
                    manifestJson = wc.DownloadString(manifestUrl);
                }

                var remoteFiles = ParseManifest(manifestJson);
                int desactualizados = 0;

                foreach (var kv in remoteFiles)
                {
                    if (IsUnsafeRelativePath(kv.Key))
                        continue;

                    string localFile = Path.Combine(localPath, kv.Key.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(localFile))
                    {
                        desactualizados++;
                        continue;
                    }

                    string localHash = HashFile(localFile);
                    if (!string.Equals(localHash, kv.Value.Hash, StringComparison.OrdinalIgnoreCase))
                        desactualizados++;
                }

                return desactualizados;
            }
            catch (WebException)
            {
                return -1;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        // Indica si hay restos de descarga (*.tmp) en la carpeta local.
        public bool HasPendingDownload()
        {
            try { return Directory.GetFiles(localPath, "*.tmp", SearchOption.AllDirectories).Length > 0; }
            catch { return false; }
        }

        // Escribe la ruta local del cliente, servidor (ip/port) e idioma (lang)
        // en el settings.json de ClassicUO. ClassicUO NO auto-resuelve esa ruta:
        // si queda vacia no arranca. Se llama al terminar el patch y tambien antes
        // de PLAY para garantizar la configuracion. settings.json NO esta en el
        // manifest (es por-usuario), por eso este metodo es el unico que lo define.
        public void WriteUODirectorySetting()
        {
            try
            {
                string settingsPath = Path.Combine(localPath, "settings.json");
                string uoDir = Path.GetFullPath(localPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                string json;
                if (File.Exists(settingsPath))
                {
                    json = File.ReadAllText(settingsPath);
                }
                else
                {
                    // Crea un settings basico si ClassicUO aun no genero el suyo.
                    json = "{\n  \"ultimaonlinedirectory\": \"\"\n}\n";
                }

                // Configura las claves (reemplaza si existe, inserta si falta):
                // ultimaonlinedirectory, ip, port y lang. Como settings.json es
                // por-usuario (NO esta en el manifest), el launcher es el unico
                // que garantiza estos valores.
                string escaped = uoDir.Replace("\\", "\\\\").Replace("\"", "\\\"");
                SetJsonKey(ref json, "ultimaonlinedirectory", '"' + escaped + '"');
                SetJsonKey(ref json, "ip", '"' + serverIp + '"');
                SetJsonKey(ref json, "port", serverPort);
                SetJsonKey(ref json, "lang", "\"ESP\"");

                File.WriteAllText(settingsPath, json);
                Status("Directorio UO / servidor configurado en settings.json", -1);
            }
            catch (Exception ex)
            {
                Status("No se pudo actualizar settings.json: " + ex.Message, -1);
            }
        }

        // Reemplaza el valor de una clave JSON si existe; si falta, la inserta
        // antes de la llave de cierre del objeto raiz. valueLiteral ya formateado
        // ("texto" con comillas, o numero desnudo).
        private static void SetJsonKey(ref string json, string key, string valueLiteral)
        {
            var regex = new System.Text.RegularExpressions.Regex(
                "\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"\\s*:\\s*\"[^\"]*\"|" +
                "\"" + System.Text.RegularExpressions.Regex.Escape(key) + "\"\\s*:\\s*[0-9]+");

            if (regex.IsMatch(json))
            {
                json = regex.Replace(json, delegate(System.Text.RegularExpressions.Match m)
                {
                    return "\"" + key + "\": " + valueLiteral;
                }, 1);
            }
            else
            {
                int cierre = json.LastIndexOf('}');
                if (cierre > 0)
                    json = json.Insert(cierre, ",\n  \"" + key + "\": " + valueLiteral);
            }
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

        private static string JsonGet(string json, string key)
        {
            string search = "\"" + key + "\": \"";
            int s = json.IndexOf(search);
            if (s < 0) return null;
            s += search.Length;
            int e = json.IndexOf("\"", s);
            if (e < 0) return null;
            return json.Substring(s, e - s);
        }

        // Valida que una ruta relativa del manifest sea segura para guardar en disco.
        // Permite subcarpetas (Digital/foo.mp3) pero rechaza traversal (../),
        // rutas absolutas con drive (C:), prefijos absolutos (/, \) y nombres
        // de archivo con caracteres invalidos en el SEGMENTO FINAL.
        private static bool IsUnsafeRelativePath(string rel)
        {
            if (string.IsNullOrEmpty(rel)) return true;
            if (Path.IsPathRooted(rel)) return true;

            string normalized = rel.Replace('\\', '/');
            string[] segments = normalized.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i] == ".." || segments[i] == ".") return true;
                if (segments[i].Length == 0) return true;
                if (segments[i].IndexOf(":", StringComparison.Ordinal) >= 0) return true;
            }

            // Solo el nombre del archivo se valida contra caracteres invalidos.
            string leaf = segments[segments.Length - 1];
            foreach (char ic in Path.GetInvalidFileNameChars())
            {
                if (leaf.IndexOf(ic) >= 0) return true;
            }
            return false;
        }
    }
}
