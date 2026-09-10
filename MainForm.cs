using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UOLauncher
{
    public class MainForm : Form
    {
        // Estado del boton-imagen en la zona PLAY.
        private enum PlayState { Play, Updating, Starting }

        private Panel topBar;
        private Panel bottomBar;
        private PictureBox picPlay;
        private Label lblStatus;
        private Label lblTitle;
        private ProgressBar progressBar;
        private WebBrowser webBrowser;
        private Patcher patcher;
        private PlayState playState = PlayState.Play;

        private string remoteUrl;
        private string localPath;
        private string classicUoExe;
        private string serverName;
        private int initialScrollOffset = 10;

        private System.Windows.Forms.Timer scrollTimer;

        public MainForm()
        {
            LoadConfig();

            this.Text = serverName ?? "UO Launcher";
            this.Size = new Size(1024, 740);
            this.MinimumSize = new Size(800, 600);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = Color.FromArgb(18, 18, 18);
            this.Icon = SystemIcons.Application;

            CreateTopBar();
            CreateWebBrowser();
            CreateBottomBar();

            if (!string.IsNullOrEmpty(remoteUrl))
                webBrowser.Navigate(remoteUrl);

            StartPatching();
        }

        // Dibuja una imagen tipo boton con texto centrado y fondo degradado.
        // Es la "imagen" que se muestra en la zona PLAY: PLAY (lista, clickeable),
        // ACTUALIZANDO (mientras patchea) o INICIANDO... (mientras arranca CUO).
        private static Bitmap DrawStateImage(string text, Color baseColor)
        {
            int w = 120, h = 34;
            var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var path = RoundedRect(2, 2, w - 4, h - 4, 6))
                {
                    Color light = Color.FromArgb(
                        Math.Min(255, baseColor.R + 30),
                        Math.Min(255, baseColor.G + 30),
                        Math.Min(255, baseColor.B + 30));
                    using (var lg = new System.Drawing.Drawing2D.LinearGradientBrush(
                        new Rectangle(2, 2, w - 4, h - 4), light, baseColor,
                        System.Drawing.Drawing2D.LinearGradientMode.Vertical))
                    {
                        g.FillPath(lg, path);
                    }
                    // Borde inferior ligeramente mas oscuro para dar volumen.
                    using (var pen = new Pen(Color.FromArgb(
                        Math.Max(0, baseColor.R - 50),
                        Math.Max(0, baseColor.G - 50),
                        Math.Max(0, baseColor.B - 50)), 1.5f))
                    {
                        g.DrawPath(pen, path);
                    }

                    using (var sb = new SolidBrush(Color.White))
                    using (var fmt = new StringFormat
                    {
                        Alignment = StringAlignment.Center,
                        LineAlignment = StringAlignment.Center
                    })
                    using (var font = new Font("Segoe UI", 10, FontStyle.Bold))
                    {
                        g.DrawString(text, font, sb, new Rectangle(2, 2, w - 4, h - 4), fmt);
                    }
                }
            }
            return bmp;
        }

        private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(int x, int y, int w, int h, int r)
        {
            var path = new System.Drawing.Drawing2D.GraphicsPath();
            path.AddArc(x, y, r * 2, r * 2, 180, 90);
            path.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
            path.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            return path;
        }

        // Cambia la imagen de la zona PLAY segun el estado.
        private void SetPlayState(PlayState st)
        {
            if (picPlay == null) return;
            playState = st;
            switch (st)
            {
                case PlayState.Updating:
                    picPlay.Image = DrawStateImage("ACTUALIZANDO", Color.FromArgb(150, 110, 30));
                    picPlay.Cursor = Cursors.Default;
                    break;
                case PlayState.Starting:
                    picPlay.Image = DrawStateImage("INICIANDO...", Color.FromArgb(20, 120, 90));
                    picPlay.Cursor = Cursors.Default;
                    break;
                default:
                    picPlay.Image = DrawStateImage("PLAY", Color.FromArgb(0, 120, 215));
                    picPlay.Cursor = Cursors.Hand;
                    break;
            }
        }

        private void LoadConfig()
        {
            string path = Path.Combine(Application.StartupPath, "appsettings.json");
            if (File.Exists(path))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    remoteUrl = JsonGet(json, "RemoteUrl");
                    localPath = JsonGet(json, "LocalPath");
                    classicUoExe = JsonGet(json, "ClassicUoExe");
                    serverName = JsonGet(json, "ServerName");
                    string scroll = JsonGet(json, "InitialScrollOffset");
                    if (!string.IsNullOrEmpty(scroll))
                    {
                        int v;
                        if (int.TryParse(scroll, out v))
                            initialScrollOffset = Math.Max(0, v);
                    }
                }
                catch { }
            }

            if (string.IsNullOrEmpty(localPath))
                localPath = Application.StartupPath;
            if (string.IsNullOrEmpty(classicUoExe))
                classicUoExe = Path.Combine(Application.StartupPath, "ClassicUO.exe");
            else if (!Path.IsPathRooted(classicUoExe))
                classicUoExe = Path.Combine(Application.StartupPath, classicUoExe);
            if (string.IsNullOrEmpty(serverName))
                serverName = "UO Launcher";
        }

        private void CreateTopBar()
        {
            topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 48,
                BackColor = Color.FromArgb(24, 24, 24)
            };

            lblTitle = new Label
            {
                Text = "  " + serverName,
                ForeColor = Color.FromArgb(200, 170, 110),
                Font = new Font("Segoe UI", 12, FontStyle.Bold),
                AutoSize = false,
                Width = 250,
                Height = 48,
                TextAlign = ContentAlignment.MiddleLeft
            };

            picPlay = new PictureBox
            {
                Size = new Size(120, 34),
                SizeMode = PictureBoxSizeMode.StretchImage,
                BackColor = Color.Transparent,
                Cursor = Cursors.Hand
            };
            picPlay.Click += BtnPlay_Click;

            lblStatus = new Label
            {
                Text = "Listo",
                ForeColor = Color.FromArgb(140, 140, 140),
                Font = new Font("Segoe UI", 9),
                AutoSize = true
            };

            topBar.Controls.AddRange(new Control[] { lblTitle, picPlay, lblStatus });
            this.Controls.Add(topBar);

            this.Resize += (s, e) => LayoutTopBar();
            Shown += (s, e) => LayoutTopBar();
            SetPlayState(PlayState.Play);
        }

        private void LayoutTopBar()
        {
            picPlay.Left = Math.Max(this.ClientSize.Width - picPlay.Width - 12, picPlay.Width + 20);
            picPlay.Top = Math.Max((48 - picPlay.Height) / 2, 6);

            lblStatus.Left = picPlay.Left - lblStatus.Width - 16;
        }

        private void CreateWebBrowser()
        {
            webBrowser = new WebBrowser
            {
                Dock = DockStyle.Fill,
                ScriptErrorsSuppressed = true,
                AllowWebBrowserDrop = false,
                IsWebBrowserContextMenuEnabled = false,
                WebBrowserShortcutsEnabled = false
            };
            webBrowser.DocumentCompleted += WebBrowser_DocumentCompleted;
            this.Controls.Add(webBrowser);
        }

        // Baja la pagina hacia abajo al cargar para que el marco superior
        // del launcher no tape el titulo. Hace reintentos con timer porque
        // el documento puede reencuadrarse al terminar de cargar imagenes.
        private void WebBrowser_DocumentCompleted(object sender, WebBrowserDocumentCompletedEventArgs e)
        {
            if (initialScrollOffset <= 0) return;
            if (e.Url != webBrowser.Url) return;

            if (scrollTimer != null)
            {
                scrollTimer.Stop();
                scrollTimer.Dispose();
            }
            scrollTimer = new System.Windows.Forms.Timer
            {
                Interval = 200
            };
            scrollTimer.Tag = 0;
            scrollTimer.Tick += (s, ev) =>
            {
                ScrollToOffset(initialScrollOffset);
                scrollTimer.Tag = (int)scrollTimer.Tag + 1;
                if ((int)scrollTimer.Tag >= 8)
                {
                    scrollTimer.Stop();
                    scrollTimer.Dispose();
                    scrollTimer = null;
                }
            };
            scrollTimer.Start();
        }

        private void ScrollToOffset(int offset)
        {
            try
            {
                if (webBrowser.Document == null) return;
                if (webBrowser.Document.Body == null) return;
                if (webBrowser.Document.Window == null) return;
                webBrowser.Document.Window.ScrollTo(0, offset);
            }
            catch { }
        }

        private void CreateBottomBar()
        {
            bottomBar = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 30,
                BackColor = Color.FromArgb(18, 18, 18)
            };

            progressBar = new ProgressBar
            {
                Dock = DockStyle.Bottom,
                Height = 4,
                Style = ProgressBarStyle.Continuous,
                ForeColor = Color.FromArgb(0, 120, 215),
                BackColor = Color.FromArgb(30, 30, 30),
                Visible = false
            };

            this.Controls.Add(progressBar);
            this.Controls.Add(bottomBar);
        }

        private void StartPatching()
        {
            patcher = new Patcher(localPath, OnPatchStatus);
            ShowLastCheckStatus();
            patcher.CheckAsync();
        }

        // Muestra en la barra de estado el resultado de la ultima verificacion
        // ("YYYY-MM-DD HH:mm:ss;failCount") antes de que el check la sobreescriba.
        private void ShowLastCheckStatus()
        {
            if (patcher == null) return;

            string last = patcher.GetLastCheck();
            if (string.IsNullOrEmpty(last)) return;

            string[] parts = last.Split(';');
            if (parts.Length != 2) return;

            int fails;
            if (!int.TryParse(parts[1], out fails)) return;

            if (fails == 0)
                lblStatus.Text = "Todo OK · " + parts[0];
            else
                lblStatus.Text = string.Format("Última verificación: {0} archivo(s) por actualizar · {1}", fails, parts[0]);
        }

        private void OnPatchStatus(PatchProgress p)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { Invoke(new Action(() => OnPatchStatus(p))); }
                catch { }
                return;
            }

            lblStatus.Text = p.Message;
            if (picPlay != null)
                lblStatus.Left = picPlay.Left - lblStatus.Width - 16;

            if (p.Percent < 0)
            {
                // Terminal/informativo: descarga acabada -> se restaura PLAY.
                // (Si ClassicUO esta arrancando, SetPlayState no lo pisa porque
                // el estado Starting tiene prioridad sobre el patch final.)
                progressBar.Visible = false;
                if (playState == PlayState.Updating)
                    SetPlayState(PlayState.Play);
                return;
            }

            // Mientras patchea (Percent>=0): imagen "ACTUALIZANDO" en la zona PLAY.
            SetPlayState(PlayState.Updating);
            lblStatus.Text = p.Message;
            if (picPlay != null)
                lblStatus.Left = picPlay.Left - lblStatus.Width - 16;
            progressBar.Visible = true;
            progressBar.Value = Math.Min(p.Percent, 100);
        }

        private async void BtnPlay_Click(object sender, EventArgs e)
        {
            // Solo responde si la imagen dice PLAY (lista para lanzar).
            if (playState != PlayState.Play) return;

            if (patcher != null && patcher.IsChecking)
            {
                lblStatus.Text = "Espera a que termine la actualización...";
                return;
            }

            // Si quedan restos de una descarga en curso/interrumpida, avisamos.
            if (patcher != null && patcher.HasPendingDownload())
            {
                var ask = MessageBox.Show(
                    "Se detectó una descarga en curso o interrumpida.\n\n" +
                    "¿Ejecutar la actualización ahora?",
                    "UO Launcher", MessageBoxButtons.YesNo, MessageBoxIcon.Information);

                if (ask == DialogResult.Yes)
                {
                    patcher.CheckAsync();
                    return;
                }
            }

            // Re-verificación por hash contra el manifest antes de lanzar.
            lblStatus.Text = "Verificando archivos...";
            int desactualizados = await Task.Run(() => patcher != null ? patcher.VerifyLocal() : -1);

            if (desactualizados == -1)
            {
                var res = MessageBox.Show(
                    "No se pudo verificar contra el manifest (sin internet?).\n\n" +
                    "¿Lanzar de todos modos?",
                    "UO Launcher", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (res != DialogResult.Yes) return;
            }
            else if (desactualizados > 0)
            {
                var res = MessageBox.Show(
                    string.Format("Hay {0} archivo(s) sin actualizar.\n\n" +
                        "¿Ejecutar la actualización ahora?", desactualizados),
                    "UO Launcher", MessageBoxButtons.YesNo, MessageBoxIcon.Information);

                if (res == DialogResult.Yes)
                {
                    patcher.CheckAsync();
                    return;
                }
                // Si elige "No", continúa con el lanzamiento (decisión del usuario).
            }

            // Asegura que ClassicUO apunte al directorio local del cliente.
            if (patcher != null) patcher.WriteUODirectorySetting();

            if (File.Exists(classicUoExe))
            {
                await LaunchClassicUo(classicUoExe);
            }
            else
            {
                var result = MessageBox.Show(
                    "ClassicUO no encontrado en:\n" + classicUoExe +
                    "\n\n¿Buscar ClassicUO.exe manualmente?",
                    "UO Launcher", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

                if (result == DialogResult.Yes)
                {
                    using (var ofd = new OpenFileDialog())
                    {
                        ofd.Filter = "ClassicUO.exe|ClassicUO.exe";
                        ofd.Title = "Seleccionar ClassicUO.exe";
                        if (ofd.ShowDialog() == DialogResult.OK)
                            await LaunchClassicUo(ofd.FileName);
                    }
                }
            }
        }

        // Lanza ClassicUO: la zona PLAY muestra "INICIANDO..." mientras el
        // proceso arranca y vuelve a "PLAY" cuando ya tiene ventana/está vivo.
        private async Task LaunchClassicUo(string exePath)
        {
            SetPlayState(PlayState.Starting);
            lblStatus.Text = "Iniciando ClassicUO...";

            try
            {
                var proc = System.Diagnostics.Process.Start(exePath);
                await Task.Run(() =>
                {
                    DateTime inicio = DateTime.Now;
                    while (DateTime.Now - inicio < TimeSpan.FromSeconds(30))
                    {
                        try
                        {
                            proc.Refresh();
                            if (proc.HasExited) break;
                            if (!string.IsNullOrEmpty(proc.MainWindowTitle)) break;
                        }
                        catch { break; }
                        System.Threading.Thread.Sleep(300);
                    }
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show("No se pudo lanzar ClassicUO:\n" + ex.Message,
                    "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }

            // ClassicUO ya arrancó (o el usuario confirmó) -> PLAY otra vez.
            lblStatus.Text = "Listo";
            SetPlayState(PlayState.Play);
        }

        private static string JsonGet(string json, string key)
        {
            string search = "\"" + key + "\": \"";
            int start = json.IndexOf(search);
            if (start < 0) return null;
            start += search.Length;
            int end = json.IndexOf("\"", start);
            if (end < 0) return null;
            return json.Substring(start, end - start);
        }
    }
}