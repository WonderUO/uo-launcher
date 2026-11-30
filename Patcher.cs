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

        // Cliente 1366x738. Mundo 1092x700. La flecha contraida (30x27) queda
        // en 1101,1. Engendro dejo el paperdoll en 1091,38, la mochila en
        // 1122,372 y el status en 1078,559. paperX en esa pantalla es 1101.
        private const int RightColumn = 265;
        private const int GameGap = 9;
        private const int TopBarY = 1;
        private const int TopBarMinimizedHeight = 27;
        private const int PaperOffsetX = -10;
        private const int PaperOffsetY = 10;
        private const int PaperY = TopBarY + TopBarMinimizedHeight + PaperOffsetY;
        private const int BagOffsetX = 21;
        private const int StatusOffsetX = -23;
        private const int GameHeightTrim = 38;
        private const double BagYRatio = 372.0 / 738.0;
        private const double StatusYRatio = 559.0 / 738.0;

        // El mundo ocupa la izquierda. La flecha queda contraida arriba a la
        // derecha, el paperdoll debajo, la mochila mas abajo y el status al
        // pie de esa columna. El ancho no escala: esas ventanas miden siempre
        // lo mismo.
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
                int paperX = Math.Max(0, area.Width - RightColumn);
                int paperDollX = Math.Max(0, paperX + PaperOffsetX);
                int gameW = Math.Max(400, paperX - GameGap);
                int gameH = Math.Max(400, area.Height - GameHeightTrim);
                int bagX = paperX + BagOffsetX;
                int bagY = (int)Math.Round(area.Height * BagYRatio);
                int statusX = Math.Max(0, paperX + StatusOffsetX);
                int statusY = (int)Math.Round(area.Height * StatusYRatio);

                // Un personaje nuevo no tiene gumps.xml. ClassicUO, si no tiene
                // una posicion guardada, escribe 100,100 en la pila y con eso
                // abre el paperdoll. Ese par se reescribe aca, despues del
                // chequeo de archivos.
                PatchPaperdollDefault(paperDollX, PaperY);
                // El creador deja al personaje congelado: la bolsa no abre
                // hasta el teletransporte a la ciudad. Ahi se abren la bolsa
                // y el status.
                PatchArrivalWindows(statusX, statusY, bagX, bagY);

                string profiles = Path.Combine(localPath, "Data", "Profiles");
                if (!Directory.Exists(profiles)) return;

                foreach (string file in Directory.GetFiles(profiles, "profile.json", SearchOption.AllDirectories))
                {
                    string json = File.ReadAllText(file);
                    SetJsonBool(ref json, "game_window_full_size", false);
                    SetJsonPoint(ref json, "game_window_position", 0, 0);
                    SetJsonPoint(ref json, "game_window_size", gameW, gameH);
                    SetJsonPoint(ref json, "window_client_bounds", area.Width, area.Height);
                    SetJsonPoint(ref json, "topbar_gump_position", paperX, TopBarY);
                    SetJsonBool(ref json, "topbar_gump_is_minimized", true);
                    File.WriteAllText(file, json);
                }

                foreach (string file in Directory.GetFiles(profiles, "gumps.xml", SearchOption.AllDirectories))
                {
                    string xml = File.ReadAllText(file);
                    string next = MoveGump(xml, 9, paperDollX, PaperY, null);
                    next = MoveGump(next, 2, bagX, bagY, new int[] { 60, 61, 62, 63 });
                    next = MoveGump(next, 12, statusX, statusY, null);
                    if (next != xml) File.WriteAllText(file, next);
                }
            }
            catch
            {
            }
        }

        // OpenPaperdoll en cuo.dll 1.1.0.337, cuando no hay posicion guardada:
        //   test eax, eax / jnz +16
        //   mov dword [rsp+28], X
        //   mov dword [rsp+2C], Y
        private static readonly byte[] PaperdollDefaultSig = new byte[]
        {
            0x85, 0xC0, 0x75, 0x10,
            0xC7, 0x44, 0x24, 0x28, 0, 0, 0, 0,
            0xC7, 0x44, 0x24, 0x2C, 0, 0, 0, 0
        };

        // Un parche anterior escribio 1091,38 en otra instruccion, que no es
        // la que abre el paperdoll. Esta firma la devuelve a 100,100.
        private static readonly byte[] MistakenDefaultSig = new byte[]
        {
            0x48, 0xB9, 0, 0, 0, 0, 0, 0, 0, 0,
            0x49, 0x89, 0x8C, 0x24, 0xC8, 0x00, 0x00, 0x00,
            0x33, 0xF6, 0x33, 0xFF, 0x41, 0x3B, 0xFD
        };

        private void PatchPaperdollDefault(int x, int y)
        {
            try
            {
                string dll = Path.Combine(localPath, "cuo.dll");
                if (!File.Exists(dll)) return;

                byte[] data = File.ReadAllBytes(dll);
                bool changed = RestoreMistakenDefault(data);
                int at = FindPaperdollDefault(data);
                if (at >= 0)
                {
                    int curX = BitConverter.ToInt32(data, at + 8);
                    int curY = BitConverter.ToInt32(data, at + 16);
                    if ((curX != x || curY != y) && IsLayoutPoint(curX, curY))
                    {
                        Buffer.BlockCopy(BitConverter.GetBytes(x), 0, data, at + 8, 4);
                        Buffer.BlockCopy(BitConverter.GetBytes(y), 0, data, at + 16, 4);
                        changed = true;
                    }
                }
                if (changed) File.WriteAllBytes(dll, data);
            }
            catch
            {
            }
        }

        private static bool RestoreMistakenDefault(byte[] data)
        {
            int at = FindMistakenDefault(data);
            if (at < 0) return false;
            int curX = BitConverter.ToInt32(data, at + 2);
            int curY = BitConverter.ToInt32(data, at + 6);
            if (curX == 100 && curY == 100) return false;
            if (!IsLayoutPoint(curX, curY)) return false;
            Buffer.BlockCopy(BitConverter.GetBytes(100), 0, data, at + 2, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(100), 0, data, at + 6, 4);
            return true;
        }

        // OnPositionChanged de PlayerMobile. Despues de avisar la posicion,
        // llama a TryOpenDoors. Ese call se desvia a una cueva que, en el
        // primer teletransporte del personaje, abre status y mochila.
        private static readonly byte[] PositionChangedSig = new byte[]
        {
            0x53, 0x48, 0x83, 0xEC, 0x20,
            0x48, 0x8B, 0xD9,
            0x0F, 0xB7, 0x4B, 0x5E,
            0x0F, 0xB7, 0x53, 0x60,
            0x4C, 0x0F, 0xBE, 0x43, 0x65
        };

        private static readonly byte[] OpenBackpackSig = new byte[]
        {
            0x57, 0x56, 0x53, 0x48, 0x83, 0xEC, 0x20,
            0x48, 0x8B, 0xD9,
            0x48, 0x8B, 0x4B, 0x18,
            0x48, 0x8B, 0x51, 0x18
        };

        // El par BA/41 B8 aparece cientos de veces. Lo que lo hace unico
        // es el call a AddStatusGump y el mov rcx, rax / mov edx, 1 que
        // siguen. Las coordenadas (bytes 4 y 10) se saltan para poder
        // reaplicar el parche despues de cambiarlas.
        private static readonly byte[] OpenStatusSiteSig = new byte[]
        {
            0x48, 0x8B, 0xCB,
            0xBA, 0, 0, 0, 0,
            0x41, 0xB8, 0, 0, 0, 0,
            0xE8, 0x8B, 0xB4, 0x05, 0x00,
            0x48, 0x8B, 0xC8,
            0xBA, 0x01, 0x00, 0x00, 0x00
        };

        private const int ContainerStep = 20;
        private const int TextCaveVirtual = 0x72C888;
        private const int TextCaveLimit = 0x72CA00;

        private void PatchArrivalWindows(int statusX, int statusY, int bagX, int bagY)
        {
            try
            {
                string dll = Path.Combine(localPath, "cuo.dll");
                if (!File.Exists(dll)) return;

                byte[] data = File.ReadAllBytes(dll);
                int pos = FindExact(data, PositionChangedSig);
                int backpack = FindExact(data, OpenBackpackSig);
                int statusSite = FindOne(data, OpenStatusSiteSig, 4, 10);
                if (pos < 0 || backpack < 0 || statusSite < 0) return;
                if (data[pos + 26] != 0x48 || data[pos + 27] != 0x8B || data[pos + 28] != 0xCB) return;
                if (data[pos + 29] != 0xE8) return;

                int statusFn = FindPrologue(data, statusSite, 0x60);
                if (statusFn < 0) return;

                int textRaw, textVa, textPtr, textVirt, textOff;
                if (!ReadTextSection(data, out textRaw, out textVa, out textPtr, out textVirt, out textOff)) return;
                if (textVa != 0x1000 || textRaw < TextCaveLimit) return;
                if (textVirt != TextCaveVirtual && textVirt != TextCaveLimit) return;

                int caveFile = textPtr + TextCaveVirtual;
                int caveRva = textVa + TextCaveVirtual;
                if (caveFile < 0 || caveFile + 0x160 > data.Length) return;

                int hooked = caveRva - (RvaOf(textVa, textPtr, pos + 29) + 5);
                bool already = BitConverter.ToInt32(data, pos + 30) == hooked;
                // Si el call ya apunta a la cueva, el destino original
                // (TryOpenDoors) esta dentro de ella. Releerlo del sitio
                // enganchado haria que la cueva se llame a si misma.
                int doorsRva = already
                    ? ReadDoorsTarget(data, caveFile, caveRva)
                    : RvaOf(textVa, textPtr, pos + 29) + 5 + BitConverter.ToInt32(data, pos + 30);
                if (doorsRva < 0) return;

                int presetX = Math.Max(0, bagX - ContainerStep);
                int presetY = Math.Max(0, bagY - ContainerStep);
                bool changed = false;
                int stateRva;
                if (!PrepareArrivalState(data, ref changed, out stateRva)) return;
                int gameSlot = ReadGameSlot(data);
                byte[] draft = BuildArrivalCave(
                    caveRva,
                    RvaOf(textVa, textPtr, statusFn),
                    RvaOf(textVa, textPtr, backpack),
                    doorsRva,
                    presetX,
                    presetY,
                    stateRva,
                    gameSlot == 0 ? 0 : 1,
                    gameSlot);
                if (draft == null || draft.Length > TextCaveLimit - TextCaveVirtual) return;
                int nameAt = draft.Length;
                byte[] cave = BuildArrivalCave(
                    caveRva,
                    RvaOf(textVa, textPtr, statusFn),
                    RvaOf(textVa, textPtr, backpack),
                    doorsRva,
                    presetX,
                    presetY,
                    stateRva,
                    gameSlot == 0 ? 0 : caveRva + nameAt,
                    gameSlot);
                if (cave == null || cave.Length != nameAt || nameAt + 107 > TextCaveLimit - TextCaveVirtual) return;

                if (textVirt != TextCaveLimit)
                {
                    Buffer.BlockCopy(BitConverter.GetBytes(TextCaveLimit), 0, data, textOff + 8, 4);
                    changed = true;
                }
                for (int i = 0; i < cave.Length; i++)
                {
                    if (data[caveFile + i] != cave[i])
                    {
                        Buffer.BlockCopy(cave, 0, data, caveFile, cave.Length);
                        changed = true;
                        break;
                    }
                }
                if (!already)
                {
                    Buffer.BlockCopy(BitConverter.GetBytes(hooked), 0, data, pos + 30, 4);
                    changed = true;
                }

                int curX = BitConverter.ToInt32(data, statusSite + 4);
                int curY = BitConverter.ToInt32(data, statusSite + 10);
                if ((curX != statusX || curY != statusY) && IsLayoutPoint(curX, curY))
                {
                    Buffer.BlockCopy(BitConverter.GetBytes(statusX), 0, data, statusSite + 4, 4);
                    Buffer.BlockCopy(BitConverter.GetBytes(statusY), 0, data, statusSite + 10, 4);
                    changed = true;
                }

                if (nameAt < TextCaveLimit - TextCaveVirtual)
                    PatchPaperdollName(data, textVa, textPtr, caveFile + nameAt, ref changed);

                if (changed) File.WriteAllBytes(dll, data);
            }
            catch
            {
            }
        }

        private static int ReadDoorsTarget(byte[] data, int caveFile, int caveRva)
        {
            byte[] tail = new byte[] { 0x48, 0x83, 0xC4, 0x20, 0x5B, 0xC3 };
            int end = caveFile + (TextCaveLimit - TextCaveVirtual);
            for (int i = caveFile; i + 8 + tail.Length <= end && i + 8 + tail.Length <= data.Length; i++)
            {
                if (data[i] != 0x48 || data[i + 1] != 0x8B || data[i + 2] != 0xCB || data[i + 3] != 0xE8) continue;
                bool ok = true;
                for (int j = 0; j < tail.Length; j++) if (data[i + 8 + j] != tail[j]) { ok = false; break; }
                if (!ok) continue;
                return caveRva + (i + 8 - caveFile) + BitConverter.ToInt32(data, i + 4);
            }
            return -1;
        }

        private static int RvaOf(int textVa, int textPtr, int file)
        {
            return textVa + (file - textPtr);
        }

        private static int FindPrologue(byte[] data, int before, int window)
        {
            byte[] head = new byte[] { 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0xD9 };
            int from = Math.Max(0, before - window);
            for (int i = before - head.Length; i >= from; i--)
            {
                bool ok = true;
                for (int j = 0; j < head.Length; j++) if (data[i + j] != head[j]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }

        private static int FindExact(byte[] data, byte[] sig)
        {
            int found = -1;
            int last = data.Length - sig.Length;
            for (int i = 0; i <= last; i++)
            {
                if (data[i] != sig[0]) continue;
                bool ok = true;
                for (int j = 1; j < sig.Length; j++) if (data[i + j] != sig[j]) { ok = false; break; }
                if (!ok) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        private static bool ReadTextSection(byte[] data, out int raw, out int va, out int ptr, out int virt, out int off)
        {
            raw = va = ptr = virt = off = 0;
            if (data.Length < 0x40) return false;
            int pe = BitConverter.ToInt32(data, 0x3C);
            if (pe < 0 || pe + 24 > data.Length) return false;
            short count = BitConverter.ToInt16(data, pe + 6);
            short opt = BitConverter.ToInt16(data, pe + 20);
            int sec = pe + 24 + opt;
            for (int i = 0; i < count; i++)
            {
                int o = sec + i * 40;
                if (o + 40 > data.Length) return false;
                if (data[o] == (byte)'.' && data[o + 1] == (byte)'t' && data[o + 2] == (byte)'e'
                    && data[o + 3] == (byte)'x' && data[o + 4] == (byte)'t')
                {
                    virt = BitConverter.ToInt32(data, o + 8);
                    va = BitConverter.ToInt32(data, o + 12);
                    raw = BitConverter.ToInt32(data, o + 16);
                    ptr = BitConverter.ToInt32(data, o + 20);
                    off = o;
                    return true;
                }
            }
            return false;
        }

        // El recolector de memoria recorre .data hasta su tamaño virtual.
        // Las coordenadas no son un objeto: si quedan dentro de ese
        // tamaño, el cliente se cierra sin un momento fijo. Se anotan
        // justo despues, en la pagina que ya esta mapeada.
        private static bool PrepareArrivalState(byte[] data, ref bool changed, out int stateRva)
        {
            stateRva = 0;
            if (data.Length < 0x40) return false;
            int pe = BitConverter.ToInt32(data, 0x3C);
            if (pe < 0 || pe + 24 > data.Length) return false;
            short count = BitConverter.ToInt16(data, pe + 6);
            short opt = BitConverter.ToInt16(data, pe + 20);
            int sec = pe + 24 + opt;
            int dataVa = 0, dataVirt = 0, dataOff = 0;
            for (int i = 0; i < count; i++)
            {
                int o = sec + i * 40;
                if (o + 40 > data.Length) return false;
                int va = BitConverter.ToInt32(data, o + 12);
                if (data[o] == (byte)'.' && data[o + 1] == (byte)'d' && data[o + 2] == (byte)'a'
                    && data[o + 3] == (byte)'t' && data[o + 4] == (byte)'a')
                {
                    dataVirt = BitConverter.ToInt32(data, o + 8);
                    dataVa = va;
                    dataOff = o;
                }
            }
            if (dataVa == 0 || dataOff == 0) return false;
            int next = int.MaxValue;
            for (int i = 0; i < count; i++)
            {
                int va = BitConverter.ToInt32(data, sec + i * 40 + 12);
                if (va > dataVa && va < next) next = va;
            }
            if (next <= dataVa) return false;
            int state = (next - 16) & ~7;
            int cover = state - dataVa;
            int pageEnd = dataVa + ((Math.Max(dataVirt, cover) + 0xFFF) & ~0xFFF);
            if (state < dataVa || state + 16 > next || state + 16 > pageEnd) return false;
            if (cover < dataVirt)
            {
                Buffer.BlockCopy(BitConverter.GetBytes(cover), 0, data, dataOff + 8, 4);
                changed = true;
            }
            stateRva = state;
            return true;
        }

        private static int ReadGameSlot(byte[] data)
        {
            int call = FindCall(data, new byte[]
            {
                0x48, 0x8B, 0x92, 0x88, 0x00, 0x00, 0x00,
                0x48, 0x8B, 0x0D, 0, 0, 0, 0,
                0x48, 0x8B, 0x49, 0x08, 0x39, 0x09, 0xE8
            }, 10);
            if (call < 0) return 0;
            for (int i = call - 4; i >= call - 20; i--)
            {
                if (data[i] != 0x48 || data[i + 1] != 0x8B || data[i + 2] != 0x0D) continue;
                return 0x1000 + (i - 0x400) + 7 + BitConverter.ToInt32(data, i + 3);
            }
            return 0;
        }

        private static byte[] BuildArrivalCave(int caveRva, int statusRva, int backpackRva, int doorsRva, int presetX, int presetY, int stateRva, int refreshRva, int gameSlot)
        {
            int playerRva = stateRva;
            int seenRva = stateRva + 8;
            int lastxRva = stateRva + 9;
            int lastyRva = stateRva + 11;
            var asm = new CaveAsm(caveRva);
            asm.Emit(0x53);                         // push rbx
            asm.Emit(0x48, 0x83, 0xEC, 0x20);       // sub rsp, 20h
            asm.Emit(0x48, 0x8B, 0xD9);             // mov rbx, rcx

            asm.Emit(0x48, 0x39, 0x1D); asm.DispAbs(playerRva, 0);
            asm.Jcc8(0x74, "same");                 // je same
            asm.Emit(0x48, 0x89, 0x1D); asm.DispAbs(playerRva, 0);
            asm.Emit(0xC6, 0x05); asm.DispAbs(seenRva, 1); asm.Emit(0x00);
            asm.Mark("same");

            asm.Emit(0x80, 0x3D); asm.DispAbs(seenRva, 1); asm.Emit(0x02);
            asm.Jcc32(0x83, "doors");               // jae doors

            asm.Emit(0x0F, 0xB7, 0x43, 0x5E);       // movzx eax, word [rbx+5Eh]
            asm.Emit(0x0F, 0xB7, 0x4B, 0x60);       // movzx ecx, word [rbx+60h]
            asm.Emit(0x80, 0x3D); asm.DispAbs(seenRva, 1); asm.Emit(0x00);
            asm.Jcc8(0x75, "tele");                 // jne tele
            asm.Emit(0x66, 0x89, 0x05); asm.DispAbs(lastxRva, 0);
            asm.Emit(0x66, 0x89, 0x0D); asm.DispAbs(lastyRva, 0);
            asm.Emit(0xC6, 0x05); asm.DispAbs(seenRva, 1); asm.Emit(0x01);
            asm.Jmp("doors");

            asm.Mark("tele");
            asm.Emit(0x0F, 0xB7, 0x15); asm.DispAbs(lastxRva, 0);
            asm.Emit(0x44, 0x0F, 0xB7, 0x05); asm.DispAbs(lastyRva, 0);
            asm.Emit(0x66, 0x89, 0x05); asm.DispAbs(lastxRva, 0);
            asm.Emit(0x66, 0x89, 0x0D); asm.DispAbs(lastyRva, 0);
            asm.Emit(0x41, 0x89, 0xC1);             // mov r9d, eax
            asm.Emit(0x41, 0x29, 0xD1);             // sub r9d, edx
            asm.Emit(0x41, 0x8B, 0xC1);             // mov eax, r9d
            asm.Emit(0xF7, 0xD8);                   // neg eax
            asm.Emit(0x41, 0x0F, 0x4C, 0xC1);       // cmovl eax, r9d
            asm.Emit(0x41, 0x89, 0xCA);             // mov r10d, ecx
            asm.Emit(0x45, 0x29, 0xC2);             // sub r10d, r8d
            asm.Emit(0x41, 0x8B, 0xCA);             // mov ecx, r10d
            asm.Emit(0xF7, 0xD9);                   // neg ecx
            asm.Emit(0x41, 0x0F, 0x4C, 0xCA);       // cmovl ecx, r10d
            asm.Emit(0x83, 0xF8, 0x08);             // cmp eax, 8
            asm.Jcc8(0x77, "open");                 // ja open
            asm.Emit(0x83, 0xF9, 0x08);             // cmp ecx, 8
            asm.Jcc8(0x76, "doors");                // jbe doors

            asm.Mark("open");
            asm.Emit(0xC6, 0x05); asm.DispAbs(seenRva, 1); asm.Emit(0x02);
            asm.Emit(0x48, 0x8B, 0x43, 0x20);       // mov rax, [rbx+20h] world
            asm.Emit(0x48, 0x85, 0xC0);
            asm.Jcc8(0x74, "doors");
            asm.Emit(0x48, 0x8B, 0x40, 0x60);       // mov rax, [rax+60h] ContainerManager
            asm.Emit(0x48, 0x85, 0xC0);
            asm.Jcc8(0x74, "doors");
            asm.Emit(0xC7, 0x40, 0x20); asm.Imm(presetX);
            asm.Emit(0xC7, 0x40, 0x24); asm.Imm(presetY);
            asm.Emit(0x48, 0x8B, 0x4B, 0x20);       // mov rcx, world
            asm.Call(statusRva);
            asm.Emit(0x48, 0x8B, 0x4B, 0x20);
            asm.Call(backpackRva);
            if (refreshRva != 0)
            {
                // El titulo del paperdoll sigue en "Nuevo Personaje" hasta
                // que el personaje aparece en la ciudad. Ahi el nombre ya
                // esta en el jugador y se copia a la ventana.
                asm.Emit(0x56);                                 // push rsi
                asm.Emit(0x50);                                 // push rax
                asm.Emit(0x48, 0x8B, 0x73, 0x20);               // mov rsi, [rbx+20h]
                asm.Emit(0x48, 0x8B, 0x93, 0x88, 0x00, 0x00, 0x00);
                asm.Emit(0x48, 0x85, 0xD2);
                asm.Jcc8(0x74, "restore");
                asm.MovRcxRip(gameSlot);
                asm.Emit(0x48, 0x8B, 0x49, 0x08);
                asm.Call(refreshRva);
                asm.Mark("restore");
                asm.Emit(0x58);
                asm.Emit(0x5E);
            }

            asm.Mark("doors");
            asm.Emit(0x48, 0x8B, 0xCB);             // mov rcx, rbx
            asm.Call(doorsRva);
            asm.Emit(0x48, 0x83, 0xC4, 0x20);       // add rsp, 20h
            asm.Emit(0x5B);                         // pop rbx
            asm.Emit(0xC3);
            return asm.Finish();
        }

        // El paperdoll pinta Mobile.Title, que solo llega con el paquete
        // 0x88. Al poner el nombre, el servidor manda el nombre nuevo en el
        // status (0x11) o en 0x98, y el titulo se queda en "Nuevo Personaje".
        // Cuando el nombre del jugador cambia, se copia al titulo y a la
        // etiqueta del paperdoll que ya esta abierto.
        private static void PatchPaperdollName(byte[] data, int textVa, int textPtr, int caveFile, ref bool changed)
        {
            int setTitle = FindPrologueBytes(data, new byte[]
            {
                0x56, 0x53, 0x48, 0x83, 0xEC, 0x28, 0x48, 0x8B, 0xDA, 0x48, 0x85, 0xDB, 0x74, 0x45
            });
            int barrierCall = FindCall(data, new byte[]
            {
                0x48, 0x8D, 0x8F, 0xB8, 0x00, 0x00, 0x00,
                0x48, 0x8B, 0xD5, 0xE8, 0, 0, 0, 0,
                0x8B, 0x97, 0x9C, 0x00, 0x00, 0x00,
                0x48, 0xC1, 0xE2, 0x20
            }, 11, 10);
            int textCall = FindCall(data, new byte[]
            {
                0x48, 0x8B, 0x8B, 0x40, 0x01, 0x00, 0x00,
                0x48, 0x8B, 0x96, 0xB8, 0x00, 0x00, 0x00,
                0x39, 0x09, 0xE8
            });
            int statusCall = FindCall(data, new byte[]
            {
                0x48, 0x8B, 0x92, 0x88, 0x00, 0x00, 0x00,
                0x48, 0x8B, 0x0D, 0, 0, 0, 0,
                0x48, 0x8B, 0x49, 0x08, 0x39, 0x09, 0xE8
            }, 10);
            int nameMark = FindPrologueBytes(data, new byte[]
            {
                0x48, 0x8B, 0x92, 0x88, 0x00, 0x00, 0x00, 0x48, 0x8B, 0xCB, 0xE8
            });
            int nameCall = nameMark < 0 ? -1 : nameMark + 0x23;
            if (nameCall > 0 && data[nameCall] != 0xE8) nameCall = -1;
            if (setTitle < 0 || barrierCall < 0 || textCall < 0 || statusCall < 0 || nameCall < 0)
                return;

            // 0x13 bytes despues del call que guarda el titulo esta el lea
            // del tipo PaperDollGump, y ahi mismo el GetGump.
            int gumpLea = barrierCall + 0x13;
            if (gumpLea < 0 || gumpLea + 12 >= data.Length || data[gumpLea] != 0x48 || data[gumpLea + 1] != 0x8D) return;
            int token = ReadLeaTarget(data, gumpLea);
            int getGump = ReadCallTarget(data, gumpLea + 7);
            if (token < 0 || getGump < 0) return;

            int caveRva = RvaOf(textVa, textPtr, caveFile);
            byte[] cave = BuildNameCave(
                caveRva,
                RvaOf(textVa, textPtr, setTitle),
                ReadCallTarget(data, barrierCall),
                getGump,
                token,
                ReadCallTarget(data, textCall));
            if (cave == null || caveFile < 0 || caveFile + cave.Length > data.Length) return;
            if (caveFile + cave.Length > textPtr + TextCaveLimit) return;

            for (int i = 0; i < cave.Length; i++)
            {
                if (data[caveFile + i] != cave[i])
                {
                    Buffer.BlockCopy(cave, 0, data, caveFile, cave.Length);
                    changed = true;
                    break;
                }
            }

            HookCall(data, statusCall, caveRva, ref changed);
            HookCall(data, nameCall, caveRva, ref changed);

            // 0x98 compara el nombre consigo mismo y nunca llama. Se anula
            // ese salto para que el cambio de nombre si refresque el titulo.
            int skip = nameMark + 0x11;
            if (skip > 0 && data[skip] == 0x75 && data[skip + 1] == 0x15)
            {
                data[skip] = 0x90;
                data[skip + 1] = 0x90;
                changed = true;
            }
        }

        private static void HookCall(byte[] data, int call, int caveRva, ref bool changed)
        {
            int rel = caveRva - (0x1000 + (call + 5 - 0x400));
            if (BitConverter.ToInt32(data, call + 1) == rel) return;
            Buffer.BlockCopy(BitConverter.GetBytes(rel), 0, data, call + 1, 4);
            changed = true;
        }

        private static byte[] BuildNameCave(int caveRva, int setTitleRva, int barrierRva, int getGumpRva, int tokenRva, int setTextRva)
        {
            var asm = new CaveAsm(caveRva);
            asm.Emit(0x56);                                 // push rsi
            asm.Emit(0x52);                                 // push rdx  nombre
            asm.Emit(0x48, 0x83, 0xEC, 0x28);
            asm.Call(setTitleRva);

            asm.Emit(0x48, 0x8B, 0x44, 0x24, 0x30);         // world
            asm.Emit(0x48, 0x8B, 0x40, 0x18);               // player
            asm.Emit(0x48, 0x89, 0x44, 0x24, 0x20);
            asm.Emit(0x48, 0x8D, 0x88, 0xB8, 0x00, 0x00, 0x00);
            asm.Emit(0x48, 0x8B, 0x54, 0x24, 0x28);
            asm.Call(barrierRva);

            asm.Emit(0x48, 0x8B, 0x44, 0x24, 0x20);
            asm.Emit(0x8B, 0x90, 0x9C, 0x00, 0x00, 0x00);
            asm.Emit(0x48, 0xC1, 0xE2, 0x20);
            asm.Emit(0x48, 0x83, 0xCA, 0x01);
            asm.LeaRcx(tokenRva);
            asm.Call(getGumpRva);
            asm.Emit(0x48, 0x85, 0xC0);
            asm.Jcc8(0x74, "done");
            asm.Emit(0x48, 0x8B, 0x88, 0x40, 0x01, 0x00, 0x00);
            asm.Emit(0x48, 0x85, 0xC9);
            asm.Jcc8(0x74, "done");
            asm.Emit(0x48, 0x8B, 0x54, 0x24, 0x28);
            asm.Call(setTextRva);

            asm.Mark("done");
            asm.Emit(0x48, 0x83, 0xC4, 0x28);
            asm.Emit(0x5A);
            asm.Emit(0x5E);
            asm.Emit(0xC3);
            return asm.Finish();
        }

        private static int FindPrologueBytes(byte[] data, byte[] sig)
        {
            int found = -1;
            int last = data.Length - sig.Length;
            for (int i = 0; i <= last; i++)
            {
                bool ok = true;
                for (int j = 0; j < sig.Length; j++) if (data[i + j] != sig[j]) { ok = false; break; }
                if (!ok) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        // Firma que termina en E8. skipFrom es el primer byte del rel32
        // cuando la firma trae un E8 en el medio.
        private static int FindCall(byte[] data, byte[] sig, int skipFrom, int e8At)
        {
            int found = -1;
            int last = data.Length - sig.Length;
            for (int i = 0; i <= last; i++)
            {
                bool ok = true;
                for (int j = 0; j < sig.Length; j++)
                {
                    if (skipFrom >= 0 && j >= skipFrom && j < skipFrom + 4) continue;
                    if (data[i + j] != sig[j]) { ok = false; break; }
                }
                if (!ok) continue;
                if (found >= 0) return -1;
                found = i + e8At;
            }
            if (found < 0 || found >= data.Length || data[found] != 0xE8) return -1;
            return found;
        }

        private static int FindCall(byte[] data, byte[] sig, int skipFrom)
        {
            return FindCall(data, sig, skipFrom, sig.Length - 1);
        }

        private static int FindCall(byte[] data, byte[] sig)
        {
            return FindCall(data, sig, -1, sig.Length - 1);
        }

        private static int ReadCallTarget(byte[] data, int call)
        {
            if (call < 0 || data[call] != 0xE8) return -1;
            return 0x1000 + (call + 5 - 0x400) + BitConverter.ToInt32(data, call + 1);
        }

        private static int ReadLeaTarget(byte[] data, int lea)
        {
            if (lea < 0 || data[lea] != 0x48 || data[lea + 1] != 0x8D) return -1;
            return 0x1000 + (lea + 7 - 0x400) + BitConverter.ToInt32(data, lea + 3);
        }

        private sealed class CaveAsm
        {
            private struct Fix
            {
                public int At;
                public int From;
                public int Size;
                public string Label;
                public int External;
            }

            private readonly int _rva;
            private readonly System.Collections.Generic.List<byte> _bytes = new System.Collections.Generic.List<byte>();
            private readonly System.Collections.Generic.Dictionary<string, int> _labels = new System.Collections.Generic.Dictionary<string, int>();
            private readonly System.Collections.Generic.List<Fix> _fix = new System.Collections.Generic.List<Fix>();

            public CaveAsm(int rva) { _rva = rva; }

            public void Emit(params byte[] bytes)
            {
                for (int i = 0; i < bytes.Length; i++) _bytes.Add(bytes[i]);
            }

            public void Mark(string label) { _labels[label] = _bytes.Count; }

            public void Imm(int value)
            {
                byte[] b = BitConverter.GetBytes(value);
                Emit(b[0], b[1], b[2], b[3]);
            }

            public void Disp(string label, int tail)
            {
                int at = _bytes.Count;
                Emit(0, 0, 0, 0);
                _fix.Add(new Fix { At = at, From = at + 4 + tail, Size = 4, Label = label, External = -1 });
            }

            public void DispAbs(int targetRva, int tail)
            {
                int at = _bytes.Count;
                Emit(0, 0, 0, 0);
                _fix.Add(new Fix { At = at, From = at + 4 + tail, Size = 4, Label = null, External = targetRva });
            }

            public void Jcc8(byte opcode, string label)
            {
                Emit(opcode);
                int at = _bytes.Count;
                Emit(0);
                _fix.Add(new Fix { At = at, From = at + 1, Size = 1, Label = label, External = -1 });
            }

            public void Jcc32(byte second, string label)
            {
                Emit(0x0F, second);
                int at = _bytes.Count;
                Emit(0, 0, 0, 0);
                _fix.Add(new Fix { At = at, From = at + 4, Size = 4, Label = label, External = -1 });
            }

            public void Jmp(string label)
            {
                Emit(0xE9);
                int at = _bytes.Count;
                Emit(0, 0, 0, 0);
                _fix.Add(new Fix { At = at, From = at + 4, Size = 4, Label = label, External = -1 });
            }

            public void Call(int targetRva)
            {
                Emit(0xE8);
                int at = _bytes.Count;
                Emit(0, 0, 0, 0);
                _fix.Add(new Fix { At = at, From = at + 4, Size = 4, Label = null, External = targetRva });
            }

            public void LeaRcx(int targetRva)
            {
                Emit(0x48, 0x8D, 0x0D);
                int at = _bytes.Count;
                Emit(0, 0, 0, 0);
                _fix.Add(new Fix { At = at, From = at + 4, Size = 4, Label = null, External = targetRva });
            }

            public void MovRcxRip(int targetRva)
            {
                Emit(0x48, 0x8B, 0x0D);
                int at = _bytes.Count;
                Emit(0, 0, 0, 0);
                _fix.Add(new Fix { At = at, From = at + 4, Size = 4, Label = null, External = targetRva });
            }

            public void Align(int n)
            {
                while ((_bytes.Count % n) != 0) _bytes.Add(0x90);
            }

            public byte[] Finish()
            {
                for (int i = 0; i < _fix.Count; i++)
                {
                    Fix f = _fix[i];
                    int next = _rva + f.From;
                    int dest = f.External >= 0 ? f.External : _rva + _labels[f.Label];
                    int rel = dest - next;
                    if (f.Size == 1)
                    {
                        if (rel < -128 || rel > 127) return null;
                        _bytes[f.At] = (byte)rel;
                    }
                    else
                    {
                        byte[] b = BitConverter.GetBytes(rel);
                        _bytes[f.At] = b[0];
                        _bytes[f.At + 1] = b[1];
                        _bytes[f.At + 2] = b[2];
                        _bytes[f.At + 3] = b[3];
                    }
                }
                // Disp() apunta al byte que sigue al disp32. En cmp/mov con
                // un inmediato detras, el RIP es el fin de la instruccion.
                return _bytes.ToArray();
            }
        }

        private static bool IsLayoutPoint(int x, int y)
        {
            return x >= 0 && x <= 8000 && y >= 0 && y <= 8000;
        }

        // Una sola coincidencia. Las coordenadas (4 bytes en xAt y en yAt) no se comparan.
        private static int FindOne(byte[] data, byte[] sig, int xAt, int yAt)
        {
            int found = -1;
            int last = data.Length - sig.Length;
            for (int i = 0; i <= last; i++)
            {
                if (data[i] != sig[0]) continue;
                bool match = true;
                for (int j = 1; j < sig.Length; j++)
                {
                    if (j >= xAt && j < xAt + 4) continue;
                    if (j >= yAt && j < yAt + 4) continue;
                    if (data[i + j] != sig[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (!match) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        private static int FindPaperdollDefault(byte[] data)
        {
            return FindOne(data, PaperdollDefaultSig, 8, 16);
        }

        private static int FindMistakenDefault(byte[] data)
        {
            return FindOne(data, MistakenDefaultSig, 2, 6);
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
