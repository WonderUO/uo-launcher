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

        private Panel captionBar;
        private PictureBox picCaption;
        private Label lblCaption;
        private Button btnMin;
        private Button btnMax;
        private Button btnClose;
        private Panel topBar;
        private Panel bottomBar;
        private PictureBox picPlay;
        private Label lblStatus;
        private ProgressBar progressBar;
        private WebBrowser webBrowser;
        private Patcher patcher;
        private PlayState playState = PlayState.Play;
        private bool launchAfterCheck;

        private string remoteUrl;
        private string localPath;
        private string classicUoExe;
        private string serverName;
        private string iconFile;
        private int initialScrollOffset = 10;

        private System.Windows.Forms.Timer scrollTimer;

        public MainForm()
        {
            LoadConfig();

            this.Text = serverName ?? "UO Launcher";
            this.FormBorderStyle = FormBorderStyle.None;
            this.Size = new Size(1024, 740);
            this.MinimumSize = new Size(800, 600);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.Padding = new Padding(1);
            this.BackColor = Color.FromArgb(18, 18, 18);
            this.DoubleBuffered = true;
            LoadWindowIcon();

            CreateWebBrowser();
            CreateTopBar();
            CreateBottomBar();
            CreateCaptionBar();

            if (!string.IsNullOrEmpty(remoteUrl))
                webBrowser.Navigate(UrlDentroDelLauncher(remoteUrl));

            StartPatching();
        }

        // La página esconde el botón de instalar cuando llega con este dato.
        private static string UrlDentroDelLauncher(string url)
        {
            if (url.IndexOf("launcher=1", StringComparison.OrdinalIgnoreCase) >= 0)
                return url;
            return url + (url.IndexOf('?') >= 0 ? "&" : "?") + "launcher=1";
        }

        // Barra propia, siempre negra. Windows 10 no deja pintar la suya.
        private void CreateCaptionBar()
        {
            captionBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 32
            };
            captionBar.MouseDown += Caption_MouseDown;
            captionBar.DoubleClick += (s, e) => ToggleMaximize();
            captionBar.Resize += (s, e) => LayoutCaption();

            picCaption = new PictureBox
            {
                Size = new Size(16, 16),
                SizeMode = PictureBoxSizeMode.CenterImage,
                BackColor = Color.Transparent
            };
            if (this.Icon != null)
            {
                using (var small = new Icon(this.Icon, 16, 16))
                    picCaption.Image = small.ToBitmap();
            }
            picCaption.MouseDown += Caption_MouseDown;
            picCaption.DoubleClick += (s, e) => ToggleMaximize();

            lblCaption = new Label
            {
                Text = this.Text,
                Font = new Font("Segoe UI", 9),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft
            };
            lblCaption.MouseDown += Caption_MouseDown;
            lblCaption.DoubleClick += (s, e) => ToggleMaximize();

            btnMin = MakeCaptionButton("—", (s, e) => this.WindowState = FormWindowState.Minimized);
            btnMax = MakeCaptionButton("□", (s, e) => ToggleMaximize());
            btnClose = MakeCaptionButton("✕", (s, e) => Close());
            btnClose.MouseEnter += (s, e) =>
            {
                btnClose.BackColor = Color.FromArgb(196, 43, 28);
                btnClose.ForeColor = Color.White;
            };
            btnClose.MouseLeave += (s, e) => ApplyCaptionColors();

            captionBar.Controls.Add(picCaption);
            captionBar.Controls.Add(lblCaption);
            captionBar.Controls.Add(btnMin);
            captionBar.Controls.Add(btnMax);
            captionBar.Controls.Add(btnClose);
            this.Controls.Add(captionBar);
            ApplyCaptionColors();
            LayoutCaption();
        }

        private Button MakeCaptionButton(string text, EventHandler onClick)
        {
            var button = new Button
            {
                Text = text,
                Size = new Size(46, 32),
                FlatStyle = FlatStyle.Flat,
                TabStop = false,
                Font = new Font("Segoe UI", 10)
            };
            button.FlatAppearance.BorderSize = 0;
            button.Click += onClick;
            return button;
        }

        private void LayoutCaption()
        {
            if (captionBar == null || btnClose == null) return;
            int h = captionBar.Height;
            btnClose.SetBounds(captionBar.Width - 46, 0, 46, h);
            btnMax.SetBounds(btnClose.Left - 46, 0, 46, h);
            btnMin.SetBounds(btnMax.Left - 46, 0, 46, h);
            lblCaption.SetBounds(32, 0, Math.Max(btnMin.Left - 36, 0), h);
            if (picCaption != null)
                picCaption.SetBounds(10, (h - 16) / 2, 16, 16);
        }

        private void Caption_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.Clicks > 1) return;
            ReleaseCapture();
            SendMessage(this.Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
        }

        private void ToggleMaximize()
        {
            if (WindowState == FormWindowState.Maximized)
            {
                WindowState = FormWindowState.Normal;
                return;
            }
            MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
            WindowState = FormWindowState.Maximized;
        }

        private void ApplyCaptionColors()
        {
            if (captionBar == null) return;
            Color back = Color.Black;
            Color fore = Color.White;
            captionBar.BackColor = back;
            lblCaption.BackColor = back;
            lblCaption.ForeColor = fore;
            foreach (Control control in captionBar.Controls)
            {
                control.BackColor = back;
                control.ForeColor = fore;
                var button = control as Button;
                if (button == null) continue;
                button.FlatAppearance.MouseOverBackColor = Color.FromArgb(45, 45, 45);
                button.FlatAppearance.MouseDownBackColor = Color.FromArgb(45, 45, 45);
            }
            btnClose.FlatAppearance.MouseOverBackColor = Color.FromArgb(196, 43, 28);
            btnClose.FlatAppearance.MouseDownBackColor = Color.FromArgb(168, 32, 20);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x84;
            if (m.Msg == WM_NCHITTEST && captionBar != null && btnMin != null)
            {
                int lp = m.LParam.ToInt32();
                int sx = (short)(lp & 0xFFFF);
                int sy = (short)((lp >> 16) & 0xFFFF);
                Point c = PointToClient(new Point(sx, sy));
                const int grip = 6;
                if (WindowState == FormWindowState.Normal)
                {
                    bool left = c.X <= grip;
                    bool right = c.X >= ClientSize.Width - grip;
                    bool top = c.Y <= grip;
                    bool bottom = c.Y >= ClientSize.Height - grip;
                    if (top && left) { m.Result = (IntPtr)13; return; }
                    if (top && right) { m.Result = (IntPtr)14; return; }
                    if (bottom && left) { m.Result = (IntPtr)16; return; }
                    if (bottom && right) { m.Result = (IntPtr)17; return; }
                    if (left) { m.Result = (IntPtr)10; return; }
                    if (right) { m.Result = (IntPtr)11; return; }
                    if (top) { m.Result = (IntPtr)12; return; }
                    if (bottom) { m.Result = (IntPtr)15; return; }
                }
                if (c.Y >= 0 && c.Y < captionBar.Height && c.X < btnMin.Left)
                {
                    m.Result = (IntPtr)2;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        private void LoadWindowIcon()
        {
            string name = string.IsNullOrEmpty(iconFile) ? "icono.ico" : iconFile;
            string iconPath = Path.IsPathRooted(name)
                ? name
                : Path.Combine(Application.StartupPath, name);
            try
            {
                if (File.Exists(iconPath))
                    this.Icon = new Icon(iconPath);
            }
            catch { }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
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
            // No redibujar el boton en cada aviso: eso lo hacia parpadear.
            if (playState == st && picPlay.Image != null) return;
            playState = st;

            Image next;
            Cursor cursor;
            switch (st)
            {
                case PlayState.Updating:
                    next = DrawStateImage("ACTUALIZANDO", Color.FromArgb(150, 110, 30));
                    cursor = Cursors.Hand;
                    break;
                case PlayState.Starting:
                    next = DrawStateImage("INICIANDO...", Color.FromArgb(20, 120, 90));
                    cursor = Cursors.Default;
                    break;
                default:
                    next = DrawStateImage("JUGAR", Color.FromArgb(0, 120, 215));
                    cursor = Cursors.Hand;
                    break;
            }

            Image previous = picPlay.Image;
            picPlay.Image = next;
            picPlay.Cursor = cursor;
            if (previous != null) previous.Dispose();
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
                    iconFile = JsonGet(json, "Icon");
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
                BackColor = Color.Black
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
                Text = "",
                ForeColor = Color.FromArgb(180, 180, 180),
                Font = new Font("Segoe UI", 9),
                AutoSize = true,
                Visible = false
            };

            topBar.Controls.AddRange(new Control[] { picPlay, lblStatus });
            this.Controls.Add(topBar);

            this.Resize += (s, e) => LayoutTopBar();
            Shown += (s, e) => LayoutTopBar();
            SetPlayState(PlayState.Play);
        }

        private void LayoutTopBar()
        {
            if (picPlay == null || topBar == null) return;

            picPlay.Left = Math.Max(this.ClientSize.Width - picPlay.Width - 12, 12);
            picPlay.Top = Math.Max((topBar.Height - picPlay.Height) / 2, 0);

            if (lblStatus == null) return;
            lblStatus.Left = picPlay.Left - lblStatus.Width - 16;
            lblStatus.Top = Math.Max((topBar.Height - lblStatus.Height) / 2, 0);
        }

        // El texto a la izquierda de JUGAR solo aparece mientras hay descarga.
        private void SetDownloadStatus(string text)
        {
            if (lblStatus == null) return;
            bool show = !string.IsNullOrEmpty(text);
            lblStatus.Text = show ? text : "";
            lblStatus.Visible = show;
            LayoutTopBar();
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
            // El primer dibujo ya es el chequeo: JUGAR no aparece y desaparece.
            SetPlayState(PlayState.Updating);
            SetDownloadStatus("Comprobando archivos...");
            progressBar.Visible = true;
            progressBar.Value = 0;
            patcher.CheckAsync();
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

            // INICIANDO no se pisa con un aviso tardio del chequeo.
            if (playState == PlayState.Starting)
                return;

            if (p.Percent < 0)
            {
                progressBar.Visible = false;
                // Al volver a JUGAR no queda texto al lado. El aviso de error
                // si el chequeo no pudo cerrar.
                bool failed = patcher == null || patcher.LastPending != 0;
                SetDownloadStatus(failed ? p.Message : "");

                if (launchAfterCheck)
                {
                    launchAfterCheck = false;
                    // Solo se abre el cliente si el chequeo cerro en 0.
                    if (!failed)
                    {
                        BeginLaunch();
                        return;
                    }
                }

                if (playState == PlayState.Updating)
                    SetPlayState(PlayState.Play);
                return;
            }

            if (playState != PlayState.Updating)
                SetPlayState(PlayState.Updating);
            SetDownloadStatus(p.Message);
            progressBar.Visible = true;
            int value = p.Percent;
            if (value < 0) value = 0;
            if (value > 100) value = 100;
            progressBar.Value = value;
        }

        private void BtnPlay_Click(object sender, EventArgs e)
        {
            if (playState == PlayState.Starting || patcher == null) return;

            // El click queda anotado. Si el chequeo de arranque sigue, al
            // terminar abre el cliente solo si los archivos quedaron bien.
            launchAfterCheck = true;
            if (patcher.IsChecking)
                return;

            SetPlayState(PlayState.Updating);
            SetDownloadStatus("Comprobando archivos...");
            progressBar.Visible = true;
            progressBar.Value = 0;
            patcher.CheckAsync();
        }

        // El cliente se abre unicamente despues de un chequeo con resultado 0.
        private async void BeginLaunch()
        {
            if (playState == PlayState.Starting) return;
            SetPlayState(PlayState.Starting);
            progressBar.Visible = false;

            if (patcher != null) patcher.WriteUODirectorySetting();

            if (File.Exists(classicUoExe))
            {
                await LaunchClassicUo(classicUoExe);
                return;
            }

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
                    {
                        await LaunchClassicUo(ofd.FileName);
                        return;
                    }
                }
            }

            SetPlayState(PlayState.Play);
        }

        // Lanza ClassicUO: la zona PLAY muestra "INICIANDO..." mientras el
        // proceso arranca y vuelve a "PLAY" cuando ya tiene ventana/está vivo.
        private async Task LaunchClassicUo(string exePath)
        {
            SetPlayState(PlayState.Starting);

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

            // ClassicUO ya arrancó (o el usuario confirmó) -> JUGAR otra vez.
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