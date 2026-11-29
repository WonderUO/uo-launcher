using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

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
        private int lastPending = -1;
        private string doneMessage = "No se pudieron comprobar los archivos.";
        private string lastCheckPath;
        private string serverIp = "uolotus.servegame.com";
        private string serverPort = "2593";

        public bool IsChecking
        {
            get { lock (this) { return checking; } }
        }

        // 0 = cliente igual al manifest. >0 = archivos que no quedaron bien.
        // -1 = no se pudo comprobar.
        public int LastPending
        {
            get { lock (this) { return lastPending; } }
        }

        private void SetLastPending(int value)
        {
            lock (this) { lastPending = value; }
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

        // Progreso de descarga sin nombres de archivo. El texto solo dice
        // cuantos archivos van, y la barra avanza por bytes.
        private void ReportDownload(long currentBytes, long totalBytes, int fileIndex, int pendingCount)
        {
            int percent = 0;
            if (totalBytes > 0)
                percent = (int)((currentBytes * 100) / totalBytes);
            else if (pendingCount > 0)
                percent = (fileIndex * 100) / pendingCount;
            if (percent < 0) percent = 0;
            if (percent > 99) percent = 99;

            onStatus(new PatchProgress
            {
                Message = "Actualizando archivos...",
                Percent = percent,
                DownloadedMB = currentBytes / (1024 * 1024),
                TotalMB = totalBytes / (1024 * 1024)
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
                // Se suelta antes del aviso final: un click en JUGAR que llegue
                // justo al terminar no queda tragado con el chequeo ya cerrado.
                lock (this)
                {
                    checking = false;
                }
            }

            Status(doneMessage, -1);
        }

        private void CheckInner()
        {
            SetLastPending(-1);
            doneMessage = "No se pudieron comprobar los archivos.";

            if (string.IsNullOrEmpty(ghOwner) || string.IsNullOrEmpty(ghRepo))
                return;

            string manifestUrl = string.Format("https://raw.githubusercontent.com/{0}/{1}/{2}/manifest.json", ghOwner, ghRepo, ghBranch);

            try
            {
                Status("Comprobando archivos...", 0);

                string manifestJson;
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "UOLauncher/1.0");
                    manifestJson = wc.DownloadString(manifestUrl);
                }

                var remoteFiles = ParseManifest(manifestJson);
                if (remoteFiles.Count == 0)
                    return;

                Directory.CreateDirectory(localPath);
                CleanupTmpFiles();

                int failed = 0;
                int updated = 0;
                int total = remoteFiles.Count;
                int index = 0;
                long totalBytes = 0;
                var pending = new List<KeyValuePair<string, ManifestEntry>>();

                // Un solo recorrido: hash una vez, la barra avanza por archivo
                // y no se muestra ningun nombre.
                foreach (var kv in remoteFiles)
                {
                    index++;
                    int sliceStart = ((index - 1) * 100) / total;
                    int sliceEnd = (index * 100) / total;
                    if (sliceEnd > 99) sliceEnd = 99;
                    if (sliceEnd < sliceStart) sliceEnd = sliceStart;
                    Status("Comprobando archivos...", sliceStart);

                    if (IsUnsafeRelativePath(kv.Key))
                    {
                        failed++;
                        Status("Comprobando archivos...", sliceEnd);
                        continue;
                    }

                    string localFile = Path.Combine(localPath, kv.Key.Replace('/', Path.DirectorySeparatorChar));

                    bool upToDate = false;
                    if (File.Exists(localFile))
                    {
                        string localHash = HashFile(localFile, delegate(long done, long length)
                        {
                            int span = sliceEnd - sliceStart;
                            int inner = length > 0 ? (int)((done * span) / length) : span;
                            int p = sliceStart + inner;
                            if (p < sliceStart) p = sliceStart;
                            if (p > sliceEnd) p = sliceEnd;
                            Status("Comprobando archivos...", p);
                        });
                        if (string.Equals(localHash, kv.Value.Hash, StringComparison.OrdinalIgnoreCase))
                            upToDate = true;
                    }

                    Status("Comprobando archivos...", sliceEnd);

                    if (!upToDate)
                    {
                        pending.Add(kv);
                        totalBytes += kv.Value.Size;
                    }
                }

                long doneBytes = 0;
                int fileIndex = 0;
                int pendingCount = pending.Count;

                foreach (var kv in pending)
                {
                    fileIndex++;
                    string fileName = kv.Key;
                    string remoteHash = kv.Value.Hash;
                    long fileSize = kv.Value.Size;

                    string localFile = Path.Combine(localPath, fileName.Replace('/', Path.DirectorySeparatorChar));
                    string localDir = Path.GetDirectoryName(localFile);
                    if (!string.IsNullOrEmpty(localDir))
                        Directory.CreateDirectory(localDir);

                    ReportDownload(doneBytes, totalBytes, fileIndex, pendingCount);

                    string fileUrl = string.Format("https://raw.githubusercontent.com/{0}/{1}/{2}/{3}", ghOwner, ghRepo, ghBranch, fileName);
                    string tmpFile = localFile + ".tmp";

                    if (!TryDownload(fileUrl, tmpFile, doneBytes, totalBytes, fileIndex, pendingCount) || !File.Exists(tmpFile))
                    {
                        failed++;
                        continue;
                    }

                    string tmpHash = HashFile(tmpFile);
                    if (!string.Equals(tmpHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(tmpFile); } catch { }
                        failed++;
                        continue;
                    }

                    try
                    {
                        if (File.Exists(localFile))
                            File.Delete(localFile);
                        File.Move(tmpFile, localFile);
                        doneBytes += fileSize;
                        updated++;
                    }
                    catch
                    {
                        try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                        failed++;
                    }
                }

                SaveLastCheck(failed);
                WriteUODirectorySetting();

                if (failed == 0)
                {
                    SetLastPending(0);
                    doneMessage = "";
                }
                else
                {
                    SetLastPending(failed);
                    doneMessage = "No se pudieron actualizar los archivos.";
                }
            }
            catch (WebException)
            {
                SetLastPending(-1);
                doneMessage = "No se pudieron comprobar los archivos.";
            }
            catch (Exception)
            {
                SetLastPending(-1);
                doneMessage = "No se pudieron comprobar los archivos.";
            }
        }

        // Baja un archivo a .tmp informando el avance, sin publicar su nombre.
        private bool TryDownload(string url, string tmpFile, long doneBytes, long totalBytes, int fileIndex, int pendingCount)
        {
            DateTime lastUi = DateTime.MinValue;
            try
            {
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "UOLauncher/1.0");
                    using (Stream input = wc.OpenRead(url))
                    using (FileStream output = File.Create(tmpFile))
                    {
                        byte[] buffer = new byte[81920];
                        int read;
                        long got = 0;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            output.Write(buffer, 0, read);
                            got += read;
                            DateTime now = DateTime.UtcNow;
                            if ((now - lastUi).TotalMilliseconds >= 200)
                            {
                                lastUi = now;
                                ReportDownload(doneBytes + got, totalBytes, fileIndex, pendingCount);
                            }
                        }
                    }
                }
                return true;
            }
            catch
            {
                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                return false;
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
                EnsureBackgroundMusicDefault();
                ApplyAdaptiveLayout(settingsPath);
            }
            catch
            {
            }
        }

        // ClassicUO copia Data/Profiles/default.json al crear un personaje nuevo.
        // reproduce_sounds_in_background hace que la musica siga sonando cuando
        // la ventana no esta en primer plano. No pisa un default.json ya existente.
        private void EnsureBackgroundMusicDefault()
        {
            try
            {
                string dir = Path.Combine(localPath, "Data", "Profiles");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "default.json");
                if (File.Exists(path)) return;

                string json =
                    "{\n" +
                    "  \"enable_sound\": true,\n" +
                    "  \"sound_volume\": 100,\n" +
                    "  \"enable_music\": true,\n" +
                    "  \"music_volume\": 100,\n" +
                    "  \"enable_footsteps_sound\": true,\n" +
                    "  \"enable_combat_music\": true,\n" +
                    "  \"reproduce_sounds_in_background\": true\n" +
                    "}\n";
                File.WriteAllText(path, json);
            }
            catch
            {
            }
        }

        // Cliente 1366x738. Mundo 1092x700. Paperdoll en 1101,-3 y mochila
        // en 1136,334. El status no se coloca.
        private const int RightColumn = 265;
        private const int GameGap = 9;
        private const int PaperY = -3;
        private const int BagOffsetX = 35;
        private const int GameHeightTrim = 38;
        private const double BagYRatio = 334.0 / 738.0;

        // El mundo ocupa la izquierda. El paperdoll queda arriba a la derecha
        // y la mochila debajo, en la misma columna. El ancho de esa columna no
        // escala: el paperdoll mide siempre lo mismo.
        //
        // PENDIENTE: la dimension del mundo (game_window_size) si se aplica y
        // queda funcional. Las bolsas y el paperdoll no terminan de abrirse en
        // el lugar deseado. Revisar mas adelante; no seguir con esto ahora.
        private void ApplyAdaptiveLayout(string settingsPath)
        {
            try
            {
                Screen screen = Screen.PrimaryScreen;
                try
                {
                    Screen atCursor = Screen.FromPoint(Cursor.Position);
                    if (atCursor != null) screen = atCursor;
                }
                catch { }

                if (screen == null) return;
                Rectangle area = screen.WorkingArea;
                if (area.Width < 800 || area.Height < 600) return;

                // settings.json solo describe la ventana de Windows. El ancho del
                // mundo lo lee ClassicUO del perfil (game_window_size).
                string profiles = Path.Combine(localPath, "Data", "Profiles");
                if (!Directory.Exists(profiles)) return;

                int paperX = Math.Max(0, area.Width - RightColumn);
                int gameW = Math.Max(400, paperX - GameGap);
                int gameH = Math.Max(400, area.Height - GameHeightTrim);
                int bagX = paperX + BagOffsetX;
                int bagY = (int)Math.Round(area.Height * BagYRatio);

                foreach (string file in Directory.GetFiles(profiles, "profile.json", SearchOption.AllDirectories))
                {
                    string json = File.ReadAllText(file);
                    SetJsonBool(ref json, "game_window_full_size", false);
                    SetJsonPoint(ref json, "game_window_position", 0, 0);
                    SetJsonPoint(ref json, "game_window_size", gameW, gameH);
                    SetJsonPoint(ref json, "window_client_bounds", area.Width, area.Height);
                    SetJsonPoint(ref json, "topbar_gump_position", paperX, 1);
                    SetJsonBool(ref json, "topbar_gump_is_minimized", true);
                    File.WriteAllText(file, json);
                }

                foreach (string file in Directory.GetFiles(profiles, "gumps.xml", SearchOption.AllDirectories))
                {
                    string xml = File.ReadAllText(file);
                    string next = MoveGump(xml, 9, paperX, PaperY, null);
                    next = MoveGump(next, 2, bagX, bagY, new int[] { 60, 61, 62, 63 });
                    if (next != xml) File.WriteAllText(file, next);
                }
            }
            catch
            {
            }
        }

        // type es el GumpType de ClassicUO. graphics == null mueve todos los
        // de ese tipo; si no, solo la mochila (graficos 0x3C-0x3F).
        private static string MoveGump(string xml, int type, int x, int y, int[] graphics)
        {
            return Regex.Replace(xml, "<gump\\b[^>]*>", delegate(Match match)
            {
                string tag = match.Value;
                int tagType;
                if (!TryReadAttr(tag, "type", out tagType) || tagType != type) return tag;
                if (graphics != null)
                {
                    int graphic;
                    if (!TryReadAttr(tag, "graphic", out graphic)) return tag;
                    bool backpack = false;
                    for (int i = 0; i < graphics.Length; i++)
                    {
                        if (graphics[i] == graphic) { backpack = true; break; }
                    }
                    if (!backpack) return tag;
                }
                tag = WriteAttr(tag, "x", x.ToString());
                tag = WriteAttr(tag, "y", y.ToString());
                return tag;
            });
        }

        private static bool TryReadAttr(string tag, string name, out int value)
        {
            value = 0;
            Match match = Regex.Match(tag, "\\b" + Regex.Escape(name) + "\\s*=\\s*\"(-?\\d+)\"");
            if (!match.Success) return false;
            return int.TryParse(match.Groups[1].Value, out value);
        }

        private static string WriteAttr(string tag, string name, string value)
        {
            var regex = new Regex("\\b" + Regex.Escape(name) + "\\s*=\\s*\"[^\"]*\"");
            string literal = name + "=\"" + value + "\"";
            if (regex.IsMatch(tag)) return regex.Replace(tag, literal, 1);

            int end = tag.LastIndexOf("/>");
            if (end < 0) end = tag.LastIndexOf('>');
            if (end < 0) return tag;
            return tag.Insert(end, " " + literal + " ");
        }

        private static void SetJsonBool(ref string json, string key, bool value)
        {
            string literal = value ? "true" : "false";
            var regex = new Regex("\"" + Regex.Escape(key) + "\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
            if (regex.IsMatch(json))
            {
                json = regex.Replace(json, "\"" + key + "\": " + literal, 1);
                return;
            }
            InsertJson(ref json, "\"" + key + "\": " + literal);
        }

        private static void SetJsonPoint(ref string json, string key, int x, int y)
        {
            string literal = "\"" + key + "\": { \"X\": " + x + ", \"Y\": " + y + " }";
            var regex = new Regex(
                "\"" + Regex.Escape(key) + "\"\\s*:\\s*\\{\\s*\"X\"\\s*:\\s*-?\\d+\\s*,\\s*\"Y\"\\s*:\\s*-?\\d+\\s*\\}",
                RegexOptions.IgnoreCase);
            if (regex.IsMatch(json))
            {
                json = regex.Replace(json, literal, 1);
                return;
            }
            InsertJson(ref json, literal);
        }

        private static void InsertJson(ref string json, string entry)
        {
            int cierre = json.LastIndexOf('}');
            if (cierre < 0) return;
            json = json.Insert(cierre, ",\n  " + entry + "\n");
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
            return HashFile(path, null);
        }

        // Hash por bloques para que la barra avance tambien dentro de un
        // archivo grande, sin esperar a que termine entero.
        private static string HashFile(string path, Action<long, long> onProgress)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
            using (var cs = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
            {
                byte[] buffer = new byte[256 * 1024];
                long total = fs.Length;
                long done = 0;
                DateTime lastUi = DateTime.MinValue;
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cs.Write(buffer, 0, read);
                    done += read;
                    if (onProgress == null) continue;

                    DateTime now = DateTime.UtcNow;
                    if (done >= total || (now - lastUi).TotalMilliseconds >= 200)
                    {
                        lastUi = now;
                        onProgress(done, total);
                    }
                }

                cs.FlushFinalBlock();
                byte[] hash = sha.Hash;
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
