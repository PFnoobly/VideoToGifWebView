using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

[assembly: System.Reflection.AssemblyTitle("FrameGIF")]
[assembly: System.Reflection.AssemblyDescription("本地视频转 GIF")]
[assembly: System.Reflection.AssemblyProduct("FrameGIF")]
[assembly: System.Reflection.AssemblyCompany("FrameGIF")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace FrameGIFLauncher
{
    internal static class Program
    {
        private const string MutexName = @"Local\FrameGIF.Native.Launcher";
        private const string ActivateEventName = @"Local\FrameGIF.Native.Activate";
        private static EventWaitHandle activationEvent;

        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    ActivateExisting();
                    return;
                }

                activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
                var host = new AppHost();
                try
                {
                    if (!host.Start())
                    {
                        host.Stop();
                        return;
                    }

                    using (var form = new MainForm(host))
                    {
                        var watcher = new Thread(() =>
                        {
                            while (!form.IsDisposed)
                            {
                                try
                                {
                                    if (activationEvent.WaitOne(300))
                                    {
                                        form.BeginInvoke(new Action(form.ActivateApp));
                                    }
                                }
                                catch
                                {
                                    break;
                                }
                            }
                        })
                        {
                            IsBackground = true,
                            Name = "FrameGIF activation watcher",
                        };
                        watcher.Start();

                        Application.Run(form);
                    }
                }
                catch (Exception error)
                {
                    AppHost.WriteLog("启动器异常: " + error);
                    MessageBox.Show(
                        "FrameGIF 启动失败：\n\n" + error.Message,
                        "FrameGIF",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                finally
                {
                    host.Stop();
                    AppHost.ClearOutput();
                    AppHost.ClearImportCache();
                    activationEvent.Dispose();
                    activationEvent = null;
                }
            }
        }

        private static void ActivateExisting()
        {
            try
            {
                using (var handle = EventWaitHandle.OpenExisting(ActivateEventName))
                {
                    handle.Set();
                }
            }
            catch
            {
                MessageBox.Show(
                    "FrameGIF 已经在运行。",
                    "FrameGIF",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }
    }

    internal sealed class RuntimeInfo
    {
        public string Url;
        public int Pid;
    }

    internal sealed class AppHost : IDisposable
    {
        public static readonly string BaseDir =
            AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        public static readonly string DataDir = Path.Combine(BaseDir, "data");
        public static readonly string RuntimeFile = Path.Combine(DataDir, "runtime.json");
        public static readonly string LogFile = Path.Combine(DataDir, "launcher.log");
        public static readonly string OutputDir = Path.Combine(BaseDir, "output");

        private Process server;
        private BackendServer backend;
        private bool disposed;

        public string Url { get; private set; }

        public static void WriteLog(string message)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.AppendAllText(
                    LogFile,
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch
            {
                // Logging is best-effort.
            }
        }

        public static void ClearLog()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(LogFile, "", Encoding.UTF8);
            }
            catch
            {
                // Ignore.
            }
        }

        public static bool IsInsideOutput(string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                var root = Path.GetFullPath(OutputDir).TrimEnd(Path.DirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void ClearDirectory(string directory, string label)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    if (!Directory.Exists(directory)) return;
                    foreach (var file in Directory.GetFiles(directory))
                    {
                        try
                        {
                            File.SetAttributes(file, FileAttributes.Normal);
                            File.Delete(file);
                        }
                        catch
                        {
                            // A preview or encoder may still hold the file.
                        }
                    }
                    foreach (var dir in Directory.GetDirectories(directory))
                    {
                        try { Directory.Delete(dir, true); } catch { }
                    }
                    if (Directory.GetFiles(directory).Length == 0 &&
                        Directory.GetDirectories(directory).Length == 0)
                    {
                        return;
                    }
                }
                catch
                {
                    // Retry after the web view releases its handles.
                }
                Thread.Sleep(180);
            }
            WriteLog(label + " 清理未完成，将在下次启动时继续");
        }

        public static void ClearOutput()
        {
            ClearDirectory(OutputDir, "output");
        }

        public static void ClearImportCache()
        {
            ClearDirectory(Path.Combine(DataDir, "uploads"), "uploads");
            ClearDirectory(Path.Combine(DataDir, "tmp"), "tmp");
        }

        public static RuntimeInfo ReadRuntime()
        {
            try
            {
                if (!File.Exists(RuntimeFile)) return null;
                var text = File.ReadAllText(RuntimeFile, Encoding.UTF8);
                var urlMatch = Regex.Match(text, "\"url\"\\s*:\\s*\"([^\"]+)\"");
                var pidMatch = Regex.Match(text, "\"pid\"\\s*:\\s*(\\d+)");
                if (!urlMatch.Success) return null;
                var info = new RuntimeInfo { Url = urlMatch.Groups[1].Value };
                if (pidMatch.Success)
                {
                    int pid;
                    if (int.TryParse(pidMatch.Groups[1].Value, out pid)) info.Pid = pid;
                }
                return info;
            }
            catch
            {
                return null;
            }
        }

        public static bool IsHealthy(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url.TrimEnd('/') + "/api/health");
                request.Method = "GET";
                request.Timeout = 900;
                request.ReadWriteTimeout = 900;
                request.Proxy = null;
                request.KeepAlive = false;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    return response.StatusCode == HttpStatusCode.OK;
                }
            }
            catch
            {
                return false;
            }
        }

        public static string FindNode()
        {
            var local = Path.Combine(BaseDir, "runtime", "node.exe");
            if (File.Exists(local)) return local;

            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var raw in path.Split(';'))
            {
                var folder = raw.Trim().Trim('"');
                if (folder.Length == 0) continue;
                try
                {
                    var candidate = Path.Combine(folder, "node.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }

            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "nodejs", "node.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "nodejs", "node.exe"),
            };
            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        public bool Start()
        {
            ClearOutput();
            ClearImportCache();
            ClearLog();
            try
            {
                backend = new BackendServer(BaseDir);
                backend.Start();
                Url = backend.Url;
                WriteLog("C# 后端已就绪: " + Url);
                return true;
            }
            catch (Exception error)
            {
                WriteLog("C# 后端启动失败: " + error);
                MessageBox.Show(
                    "本地服务启动失败。\n\n" + error.Message,
                    "FrameGIF",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }
        }

        private bool StartServer()
        {
            var node = FindNode();
            var script = Path.Combine(BaseDir, "server", "server.cjs");

            if (node == null)
            {
                MessageBox.Show(
                    "未找到 Node.js 运行库。\n\n请确认 runtime\\node.exe 存在，或安装 Node.js 20.19+ 后重试。",
                    "FrameGIF",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }
            if (!File.Exists(script))
            {
                MessageBox.Show(
                    "未找到 server\\server.cjs，请确认程序文件完整。",
                    "FrameGIF",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }

            ClearLog();
            WriteLog("Node: " + node);
            WriteLog("Script: " + script);

            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = node,
                    Arguments = "\"" + script + "\"",
                    WorkingDirectory = BaseDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                start.EnvironmentVariables["FRAMEGIF_NO_OPEN"] = "1";

                server = new Process
                {
                    StartInfo = start,
                    EnableRaisingEvents = true,
                };
                server.OutputDataReceived += (sender, args) =>
                {
                    if (!string.IsNullOrEmpty(args.Data)) WriteLog("OUT " + args.Data);
                };
                server.ErrorDataReceived += (sender, args) =>
                {
                    if (!string.IsNullOrEmpty(args.Data)) WriteLog("ERR " + args.Data);
                };
                server.Start();
                server.BeginOutputReadLine();
                server.BeginErrorReadLine();
                WriteLog("服务进程 PID=" + server.Id);
            }
            catch (Exception error)
            {
                WriteLog("启动服务失败: " + error);
                MessageBox.Show(
                    "本地服务启动失败。\n\n" + error.Message,
                    "FrameGIF",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }

            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                if (server.HasExited)
                {
                    MessageBox.Show(
                        "本地服务提前退出。\n\n" + TailLog(),
                        "FrameGIF",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return false;
                }

                var info = ReadRuntime();
                if (info != null && info.Pid == server.Id && IsHealthy(info.Url))
                {
                    Url = info.Url;
                    WriteLog("服务已就绪: " + Url);
                    return true;
                }
                Thread.Sleep(160);
            }

            MessageBox.Show(
                "等待本地服务超时。\n\n" + TailLog(),
                "FrameGIF",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return false;
        }

        private static string TailLog()
        {
            try
            {
                if (!File.Exists(LogFile)) return "（没有日志）";
                var text = File.ReadAllText(LogFile, Encoding.UTF8);
                if (text.Length > 1800) text = text.Substring(text.Length - 1800);
                return text.Trim();
            }
            catch
            {
                return "（无法读取日志）";
            }
        }

        public void Stop()
        {
            if (disposed) return;
            disposed = true;
            if (backend != null)
            {
                try { backend.Dispose(); } catch { }
                backend = null;
            }
            if (server == null) return;

            try
            {
                if (!server.HasExited)
                {
                    var kill = new ProcessStartInfo
                    {
                        FileName = "taskkill",
                        Arguments = "/PID " + server.Id + " /T /F",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    using (var process = Process.Start(kill))
                    {
                        if (process != null) process.WaitForExit(2500);
                    }
                }
            }
            catch (Exception error)
            {
                WriteLog("停止服务失败: " + error.Message);
            }
            finally
            {
                try { server.Dispose(); } catch { }
                server = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }

    internal sealed class MainForm : Form
    {
        private const int WM_NCHITTEST = 0x0084;
        private const int HTCLIENT = 1;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;
        private const int HT_CAPTION = 2;
        private const int WM_NCLBUTTONDOWN = 0x00A1;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private readonly AppHost host;
        private readonly Label loadingLabel;
        private readonly System.Windows.Forms.Timer navigationTimer;
        private WebView2 webView;
        private bool initialized;
        private int navigationRetries;

        public MainForm(AppHost host)
        {
            this.host = host;
            Text = "FrameGIF · 视频转 GIF";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            var workArea = Screen.PrimaryScreen.WorkingArea;
            ClientSize = new Size(
                Math.Min(1440, workArea.Width - 80),
                Math.Min(900, workArea.Height - 80));
            MinimumSize = new Size(960, 640);
            BackColor = Color.FromArgb(10, 12, 17);
            Padding = new Padding(6);
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);

            loadingLabel = new Label
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(10, 12, 17),
                ForeColor = Color.FromArgb(185, 194, 210),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Regular),
                Text = "FrameGIF\n\n正在准备界面…\n首次启动可能需要几秒钟",
            };
            Controls.Add(loadingLabel);

            webView = new WebView2
            {
                Dock = DockStyle.Fill,
                Visible = false,
                DefaultBackgroundColor = Color.FromArgb(10, 12, 17),
            };
            Controls.Add(webView);
            webView.BringToFront();

            navigationTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            navigationTimer.Tick += delegate { RetryNavigationIfNeeded(); };

            Shown += delegate { var ignored = InitializeWebViewAsync(); };
            Resize += delegate
            {
                UpdateFramePadding();
                PostWindowState();
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ClassStyle |= 0x00020000; // CS_DROPSHADOW
                return parameters;
            }
        }

        public void ActivateApp()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            Activate();
            SetForegroundWindow(Handle);
        }

        private void UpdateFramePadding()
        {
            Padding = WindowState == FormWindowState.Maximized ? new Padding(0) : new Padding(6);
        }

        private async Task InitializeWebViewAsync()
        {
            if (initialized) return;
            initialized = true;

            try
            {
                var userDataFolder = Path.Combine(AppHost.DataDir, "webview2");
                Directory.CreateDirectory(userDataFolder);
                AppHost.WriteLog("WebView2 初始化开始，URL=" + host.Url);
                var environmentOptions = new CoreWebView2EnvironmentOptions("--no-proxy-server");
                var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder, environmentOptions);
                AppHost.WriteLog("WebView2 环境已创建");
                await webView.EnsureCoreWebView2Async(environment);
                AppHost.WriteLog("WebView2 控制器已就绪");
                if (IsDisposed) return;

                var core = webView.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = true;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = true;
                core.WebMessageReceived += OnWebMessageReceived;
                core.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs args)
                {
                    AppHost.WriteLog("开始导航事件: " + args.Uri);
                };
                core.NavigationCompleted += OnNavigationCompleted;
                core.ProcessFailed += delegate(object sender, CoreWebView2ProcessFailedEventArgs args)
                {
                    AppHost.WriteLog("WebView2 进程失败: " + args.ProcessFailedKind);
                };
                core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs args)
                {
                    args.Handled = true;
                };

                webView.Visible = true;
                webView.BringToFront();
                AppHost.WriteLog("开始导航: " + host.Url);
                await Task.Delay(350);
                core.Navigate(host.Url);
                navigationRetries = 0;
                navigationTimer.Start();
            }
            catch (Exception error)
            {
                AppHost.WriteLog("WebView2 初始化失败: " + error);
                if (!IsDisposed)
                {
                    loadingLabel.Text = "WebView2 初始化失败\n\n" + error.Message;
                    MessageBox.Show(
                        "无法启动 WebView2 界面。\n\n" + error.Message +
                        "\n\n请安装 Microsoft Edge WebView2 Runtime 后重试。",
                        "FrameGIF",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
            }
        }

        private void RetryNavigationIfNeeded()
        {
            if (IsDisposed || webView == null || webView.CoreWebView2 == null)
            {
                navigationTimer.Stop();
                return;
            }
            navigationRetries++;
            if (navigationRetries > 3)
            {
                navigationTimer.Stop();
                loadingLabel.Text = "界面加载超时\n\n请检查本地服务是否正常运行。";
                return;
            }

            AppHost.WriteLog("导航超时，重试 " + navigationRetries);
            try
            {
                webView.CoreWebView2.Navigate(host.Url + "?navretry=" + navigationRetries);
            }
            catch (Exception error)
            {
                AppHost.WriteLog("导航重试失败: " + error.Message);
            }
        }

        private void OnNavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (IsDisposed) return;
            AppHost.WriteLog("导航完成: success=" + args.IsSuccess + " status=" + args.WebErrorStatus);
            if (args.IsSuccess)
            {
                navigationTimer.Stop();
                loadingLabel.Visible = false;
                webView.Visible = true;
                webView.BringToFront();
                webView.Focus();
                PostWindowState();
            }
            else
            {
                loadingLabel.Text = "界面加载失败\n\n" + args.WebErrorStatus;
                loadingLabel.Visible = true;
                webView.Visible = false;
            }
        }

        private static string DefaultSaveFolder()
        {
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloads)) return downloads;
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        private void PostSaveResult(string message)
        {
            try
            {
                if (webView != null && webView.CoreWebView2 != null)
                {
                    webView.CoreWebView2.PostWebMessageAsString(message);
                }
            }
            catch
            {
                // The web view may be shutting down.
            }
        }

        private void HandleSaveGif(string message)
        {
            const string prefix = "frame:save-gif|";
            try
            {
                var payload = message.Substring(prefix.Length);
                var parts = payload.Split(new[] { '|' }, 2);
                if (parts.Length != 2) throw new InvalidOperationException("保存参数不完整");

                var sourcePath = Uri.UnescapeDataString(parts[0]);
                var fileName = Path.GetFileName(Uri.UnescapeDataString(parts[1]));
                if (string.IsNullOrEmpty(fileName)) fileName = Path.GetFileName(sourcePath);
                if (!AppHost.IsInsideOutput(sourcePath) || !File.Exists(sourcePath))
                {
                    throw new InvalidOperationException("导出文件不存在或不在临时目录中");
                }

                var selected = string.Empty;
                while (true)
                {
                    using (var dialog = new SaveFileDialog())
                    {
                        dialog.Title = "保存 GIF";
                        dialog.Filter = "GIF 图片 (*.gif)|*.gif|所有文件 (*.*)|*.*";
                        dialog.DefaultExt = "gif";
                        dialog.AddExtension = true;
                        dialog.FileName = fileName;
                        dialog.InitialDirectory = DefaultSaveFolder();
                        dialog.OverwritePrompt = true;
                        if (dialog.ShowDialog(this) != DialogResult.OK)
                        {
                            PostSaveResult("frame:save:cancel");
                            return;
                        }
                        selected = dialog.FileName;
                    }

                    if (!AppHost.IsInsideOutput(selected)) break;
                    MessageBox.Show(
                        this,
                        "不能把 GIF 保存到 output 文件夹。\n\n" +
                        "output 是临时目录，退出 FrameGIF 时会自动清空。\n" +
                        "请选择其他位置保存。",
                        "FrameGIF",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    fileName = Path.GetFileName(selected);
                }

                File.Copy(sourcePath, selected, true);
                AppHost.WriteLog("已保存 GIF: " + selected);
                PostSaveResult("frame:save:ok|" + Uri.EscapeDataString(selected));
            }
            catch (Exception error)
            {
                AppHost.WriteLog("保存 GIF 失败: " + error);
                PostSaveResult("frame:save:error|" + Uri.EscapeDataString(error.Message));
            }
        }

        private void HandleOpenFolder(string message)
        {
            const string prefix = "frame:open-folder|";
            try
            {
                var folder = Path.GetFullPath(Uri.UnescapeDataString(message.Substring(prefix.Length)));
                var output = Path.GetFullPath(AppHost.OutputDir).TrimEnd(Path.DirectorySeparatorChar);
                if (!string.Equals(folder.TrimEnd(Path.DirectorySeparatorChar), output,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("只能打开导出暂存目录");
                }
                Directory.CreateDirectory(folder);
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) throw new InvalidOperationException("无法连接 Windows Shell");
                object shell = null;
                try
                {
                    shell = Activator.CreateInstance(shellType);
                    shellType.InvokeMember(
                        "Explore",
                        System.Reflection.BindingFlags.InvokeMethod,
                        null,
                        shell,
                        new object[] { folder });
                }
                finally
                {
                    if (shell != null) Marshal.ReleaseComObject(shell);
                }
            }
            catch (Exception error)
            {
                AppHost.WriteLog("打开暂存目录失败: " + error);
                MessageBox.Show(
                    this,
                    "无法打开暂存目录。\n\n" + error.Message,
                    "FrameGIF",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private void HandleCopyGif(string message)
        {
            const string prefix = "frame:copy-gif|";
            try
            {
                var sourcePath = Uri.UnescapeDataString(message.Substring(prefix.Length));
                if (!AppHost.IsInsideOutput(sourcePath) || !File.Exists(sourcePath))
                {
                    throw new InvalidOperationException("导出文件不存在或不在临时目录中");
                }

                var clipboardDir = Path.Combine(AppHost.DataDir, "clipboard");
                Directory.CreateDirectory(clipboardDir);
                foreach (var oldFile in Directory.GetFiles(clipboardDir))
                {
                    try { File.Delete(oldFile); } catch { }
                }
                var clipboardPath = Path.Combine(clipboardDir, Path.GetFileName(sourcePath));
                File.Copy(sourcePath, clipboardPath, true);

                var files = new StringCollection();
                files.Add(clipboardPath);
                var data = new DataObject();
                data.SetFileDropList(files);
                Clipboard.SetDataObject(data, true);
                PostSaveResult("frame:copy-gif:ok");
            }
            catch (Exception error)
            {
                AppHost.WriteLog("复制 GIF 失败: " + error);
                PostSaveResult("frame:copy-gif:error|" + Uri.EscapeDataString(error.Message));
            }
        }

        private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            string message;
            try
            {
                message = args.TryGetWebMessageAsString();
            }
            catch
            {
                return;
            }

            switch (message)
            {
                case "frame:minimize":
                    WindowState = FormWindowState.Minimized;
                    break;
                case "frame:maximize":
                    WindowState = WindowState == FormWindowState.Maximized
                        ? FormWindowState.Normal
                        : FormWindowState.Maximized;
                    break;
                case "frame:close":
                    Close();
                    break;
                case "frame:drag":
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HT_CAPTION, IntPtr.Zero);
                    break;
                default:
                    if (message.StartsWith("frame:save-gif|", StringComparison.Ordinal))
                    {
                        HandleSaveGif(message);
                    }
                    else if (message.StartsWith("frame:copy-gif|", StringComparison.Ordinal))
                    {
                        HandleCopyGif(message);
                    }
                    else if (message.StartsWith("frame:open-folder|", StringComparison.Ordinal))
                    {
                        HandleOpenFolder(message);
                    }
                    break;
            }
        }

        private void PostWindowState()
        {
            try
            {
                if (webView == null || webView.CoreWebView2 == null) return;
                webView.CoreWebView2.PostWebMessageAsString(
                    "frame:maximized:" + (WindowState == FormWindowState.Maximized ? "1" : "0"));
            }
            catch
            {
                // The web view may be shutting down.
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == WM_NCHITTEST && WindowState != FormWindowState.Maximized)
            {
                base.WndProc(ref message);
                if ((int)message.Result == HTCLIENT)
                {
                    var x = (short)((long)message.LParam & 0xFFFF);
                    var y = (short)(((long)message.LParam >> 16) & 0xFFFF);
                    var point = PointToClient(new Point(x, y));
                    var border = Math.Max(4, Padding.Left);
                    var left = point.X < border;
                    var right = point.X >= ClientSize.Width - border;
                    var top = point.Y < border;
                    var bottom = point.Y >= ClientSize.Height - border;

                    if (top && left) message.Result = (IntPtr)HTTOPLEFT;
                    else if (top && right) message.Result = (IntPtr)HTTOPRIGHT;
                    else if (bottom && left) message.Result = (IntPtr)HTBOTTOMLEFT;
                    else if (bottom && right) message.Result = (IntPtr)HTBOTTOMRIGHT;
                    else if (left) message.Result = (IntPtr)HTLEFT;
                    else if (right) message.Result = (IntPtr)HTRIGHT;
                    else if (top) message.Result = (IntPtr)HTTOP;
                    else if (bottom) message.Result = (IntPtr)HTBOTTOM;
                }
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            navigationTimer.Stop();
            host.Stop();
            if (webView != null)
            {
                try
                {
                    webView.Dispose();
                }
                catch
                {
                    // Ignore shutdown races.
                }
                webView = null;
            }
            AppHost.ClearOutput();
            AppHost.ClearImportCache();
            base.OnFormClosing(e);
        }
    }
}
