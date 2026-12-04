using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FrameGIFLauncher
{
    internal sealed class BackendException : Exception
    {
        public string Code { get; private set; }
        public int Status { get; private set; }
        public string Details { get; private set; }

        public BackendException(string message, string code = "ERROR", int status = 500, string details = "")
            : base(message)
        {
            Code = code;
            Status = status;
            Details = details;
        }
    }

    internal sealed class VideoInfoData
    {
        public double Duration;
        public int Width;
        public int Height;
        public int DisplayWidth;
        public int DisplayHeight;
        public double Fps;
        public string Codec;
        public string AudioCodec;
        public bool HasAudio;
        public string Container;
        public string Extension;
        public long Size;
        public double Rotation;
        public bool PreviewFriendly;
    }

    internal sealed class VideoItem
    {
        public string Id;
        public string InputPath;
        public string PreviewPath;
        public string ProxyPath;
        public string Name;
        public VideoInfoData Info;
        public string[] ThumbPaths;
        public string PosterPath;
        public bool ProxyPending;
        public string ProxyStatus;
        public bool ProxyReady;
        public string ProxyError;
        public long Version;
    }

    internal sealed class OutputItem
    {
        public string Path;
        public string Name;
    }

    internal sealed class FfmpegJob
    {
        public Process Process;
        public bool Cancelled;
        public bool TimedOut;
    }

    internal sealed class SseClient
    {
        public HttpListenerResponse Response;
        public Stream Stream;
        public object Sync = new object();
    }

    internal sealed class BackendServer : IDisposable
    {
        private readonly string root;
        private readonly string distRoot;
        private readonly string dataRoot;
        private readonly string uploadRoot;
        private readonly string tmpRoot;
        private readonly string outputRoot;
        private readonly string ffmpegPath;
        private readonly object stateLock = new object();
        private readonly Dictionary<string, VideoItem> videos = new Dictionary<string, VideoItem>();
        private readonly Dictionary<string, OutputItem> outputs = new Dictionary<string, OutputItem>();
        private readonly List<SseClient> sseClients = new List<SseClient>();
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private HttpListener listener;
        private Task loopTask;
        private bool disposed;
        private FfmpegJob activeExport;
        private FfmpegJob activeEstimate;
        private string ffmpegVersion;
        private string ffmpegError;
        private const int DefaultPort = 47821;
        private const long MaxUpload = 16L * 1024 * 1024 * 1024;

        public string Url { get; private set; }

        private static readonly string[] SupportedExtensions = new[]
        {
            ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".flv", ".f4v",
            ".mpg", ".mpeg", ".mpe", ".m1v", ".mpv", ".ts", ".mts", ".m2ts", ".3gp",
            ".3g2", ".ogv", ".vob", ".asf", ".mxf", ".rm", ".rmvb", ".divx", ".xvid",
            ".dv", ".nut", ".y4m",
        };

        private static readonly Dictionary<string, HashSet<string>> PreviewFriendly =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                { "mp4", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264", "av1", "vp9" } },
                { "m4v", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264" } },
                { "mov", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "h264" } },
                { "webm", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "vp8", "vp9", "av1" } },
                { "ogv", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "theora" } },
            };

        private static readonly HashSet<string> DitherAlgos =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "sierra2_4a", "bayer", "floyd_steinberg", "sierra2", "atkinson", "burkes",
            };

        public BackendServer(string root)
        {
            this.root = root.TrimEnd(Path.DirectorySeparatorChar);
            distRoot = Path.Combine(this.root, "dist");
            dataRoot = Path.Combine(this.root, "data");
            uploadRoot = Path.Combine(dataRoot, "uploads");
            tmpRoot = Path.Combine(dataRoot, "tmp");
            outputRoot = Path.Combine(this.root, "output");
            ffmpegPath = Path.Combine(this.root, "ffmpeg.exe");
        }

        public void Start()
        {
            Directory.CreateDirectory(uploadRoot);
            Directory.CreateDirectory(tmpRoot);
            Directory.CreateDirectory(outputRoot);
            json.MaxJsonLength = 32 * 1024 * 1024;

            if (!File.Exists(ffmpegPath))
            {
                ffmpegError = "工作区中未找到 ffmpeg.exe";
            }
            else
            {
                try
                {
                    var version = RunProcess(ffmpegPath, new[] { "-version" }, 8000, null, false);
                    ffmpegVersion = FirstNonEmptyLine(version.Stdout);
                }
                catch (Exception error)
                {
                    ffmpegError = error.Message;
                }
            }

            for (var offset = 0; offset < 80; offset++)
            {
                var port = DefaultPort + offset;
                var candidate = new HttpListener();
                candidate.Prefixes.Add("http://127.0.0.1:" + port + "/");
                try
                {
                    candidate.Start();
                    listener = candidate;
                    Url = "http://127.0.0.1:" + port;
                    AppHost.WriteLog("C# 服务已启动: " + Url);
                    loopTask = Task.Run((Func<Task>)LoopAsync);
                    return;
                }
                catch
                {
                    try { candidate.Close(); } catch { }
                }
            }
            throw new InvalidOperationException("无法启动本地 HTTP 服务（端口均被占用）");
        }

        private async Task LoopAsync()
        {
            while (!disposed && listener != null && listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
                var ignored = Task.Run(() => HandleAsync(context));
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            try
            {
                await RouteAsync(context).ConfigureAwait(false);
            }
            catch (BackendException error)
            {
                TrySendError(context.Response, error.Status, error.Code, error.Message, error.Details);
            }
            catch (Exception error)
            {
                AppHost.WriteLog("HTTP 错误: " + error);
                TrySendError(context.Response, 500, "INTERNAL_ERROR", error.Message, "");
            }
        }

        private async Task RouteAsync(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;
            var path = Uri.UnescapeDataString(request.Url.AbsolutePath);

            if (request.HttpMethod == "OPTIONS")
            {
                response.StatusCode = 204;
                response.Headers["Access-Control-Allow-Origin"] = "*";
                response.Headers["Access-Control-Allow-Methods"] = "GET, POST, HEAD, OPTIONS";
                response.Headers["Access-Control-Allow-Headers"] = "Content-Type, X-File-Name, Range";
                response.Close();
                return;
            }

            if (path == "/api/health")
            {
                SendJson(response, 200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "data", new Dictionary<string, object> { { "status", "ok" }, { "videos", videos.Count } } },
                });
                return;
            }

            if (path == "/api/info")
            {
                SendJson(response, 200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "data", BuildAppInfo() },
                });
                return;
            }

            if (path == "/api/events" && request.HttpMethod == "GET")
            {
                AddSseClient(response);
                return;
            }

            if (path == "/api/import" && request.HttpMethod == "POST")
            {
                await ImportAsync(context).ConfigureAwait(false);
                return;
            }

            if (path == "/api/estimate" && request.HttpMethod == "POST")
            {
                await EstimateAsync(context).ConfigureAwait(false);
                return;
            }

            if (path == "/api/export" && request.HttpMethod == "POST")
            {
                await ExportAsync(context).ConfigureAwait(false);
                return;
            }

            if (path == "/api/export/cancel" && request.HttpMethod == "POST")
            {
                var active = activeExport;
                if (active != null)
                {
                    active.Cancelled = true;
                    Kill(active);
                }
                SendJson(response, 200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "data", new Dictionary<string, object> { { "cancelled", active != null } } },
                });
                return;
            }

            if (path == "/api/reveal" && request.HttpMethod == "POST")
            {
                var body = ReadJsonBody(request);
                var target = Path.GetFullPath(GetString(body, "path"));
                var opened = RevealPath(target);
                SendJson(response, 200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "data", opened },
                });
                return;
            }

            var match = Regex.Match(path, "^/api/videos/([a-f0-9]+)/ensure-proxy$");
            if (match.Success && request.HttpMethod == "POST")
            {
                VideoItem video;
                lock (stateLock) videos.TryGetValue(match.Groups[1].Value, out video);
                if (video == null) throw new BackendException("视频不存在", "VIDEO_NOT_FOUND", 404);
                var result = await EnsureProxyAsync(video, "manual").ConfigureAwait(false);
                SendJson(response, 200, new Dictionary<string, object> { { "ok", true }, { "data", result } });
                return;
            }

            match = Regex.Match(path, "^/api/outputs/([a-f0-9]+)/download$");
            if (match.Success)
            {
                OutputItem output;
                lock (stateLock) outputs.TryGetValue(match.Groups[1].Value, out output);
                if (output == null) throw new BackendException("文件不存在", "OUTPUT_NOT_FOUND", 404);
                await StreamFileAsync(request, response, output.Path, true, output.Name).ConfigureAwait(false);
                return;
            }

            match = Regex.Match(path, "^/api/outputs/([a-f0-9]+)$");
            if (match.Success)
            {
                OutputItem output;
                lock (stateLock) outputs.TryGetValue(match.Groups[1].Value, out output);
                if (output == null) throw new BackendException("文件不存在", "OUTPUT_NOT_FOUND", 404);
                await StreamFileAsync(request, response, output.Path, false, output.Name).ConfigureAwait(false);
                return;
            }

            match = Regex.Match(path, "^/media/([a-f0-9]+)$");
            if (match.Success)
            {
                VideoItem video;
                lock (stateLock) videos.TryGetValue(match.Groups[1].Value, out video);
                if (video == null) throw new BackendException("视频不存在", "VIDEO_NOT_FOUND", 404);
                var mediaPath = !string.IsNullOrEmpty(video.PreviewPath) && File.Exists(video.PreviewPath)
                    ? video.PreviewPath
                    : video.InputPath;
                await StreamFileAsync(request, response, mediaPath, false, null).ConfigureAwait(false);
                return;
            }

            match = Regex.Match(path, "^/poster/([a-f0-9]+)$");
            if (match.Success)
            {
                VideoItem video;
                lock (stateLock) videos.TryGetValue(match.Groups[1].Value, out video);
                if (video == null || string.IsNullOrEmpty(video.PosterPath) || !File.Exists(video.PosterPath))
                    throw new BackendException("封面不存在", "POSTER_NOT_FOUND", 404);
                await StreamFileAsync(request, response, video.PosterPath, false, null).ConfigureAwait(false);
                return;
            }

            match = Regex.Match(path, "^/thumb/([a-f0-9]+)/(\\d+)$");
            if (match.Success)
            {
                VideoItem video;
                lock (stateLock) videos.TryGetValue(match.Groups[1].Value, out video);
                var index = int.Parse(match.Groups[2].Value);
                if (video == null || video.ThumbPaths == null || index < 0 || index >= video.ThumbPaths.Length ||
                    string.IsNullOrEmpty(video.ThumbPaths[index]) || !File.Exists(video.ThumbPaths[index]))
                    throw new BackendException("缩略图不存在", "THUMB_NOT_FOUND", 404);
                await StreamFileAsync(request, response, video.ThumbPaths[index], false, null).ConfigureAwait(false);
                return;
            }

            if (request.HttpMethod == "GET" || request.HttpMethod == "HEAD")
            {
                ServeStatic(response, path);
                return;
            }

            throw new BackendException("请求方式不支持", "METHOD_NOT_ALLOWED", 405);
        }

        private Dictionary<string, object> BuildAppInfo()
        {
            var exts = new List<object>();
            foreach (var ext in SupportedExtensions) exts.Add(ext);
            return new Dictionary<string, object>
            {
                { "mode", "web" },
                { "version", "1.0.0" },
                { "ffmpegReady", File.Exists(ffmpegPath) },
                { "ffmpegPath", ffmpegPath },
                { "ffmpegVersion", ffmpegVersion ?? "" },
                { "ffmpegError", ffmpegError ?? "" },
                { "platform", "win32" },
                { "supportedExtensions", exts },
                { "versions", new Dictionary<string, object> { { "electron", "" }, { "chrome", "" } } },
                { "isPackaged", true },
            };
        }

        private async Task ImportAsync(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;
            var rawName = request.Headers["X-File-Name"];
            if (string.IsNullOrEmpty(rawName)) throw new BackendException("缺少文件名", "NO_FILE_NAME", 400);
            string originalName;
            try { originalName = Uri.UnescapeDataString(rawName); }
            catch { originalName = rawName; }
            originalName = Path.GetFileName(originalName);
            var ext = Path.GetExtension(originalName).ToLowerInvariant();
            if (!SupportedExtensions.Contains(ext))
                throw new BackendException("不支持 " + (ext.Length > 0 ? ext : "该") + " 格式，请拖入 FFmpeg 支持的视频文件",
                    "UNSUPPORTED_EXTENSION", 415);

            if (request.ContentLength64 > MaxUpload)
                throw new BackendException("视频超过 16 GB 上限", "FILE_TOO_LARGE", 413);

            var id = Guid.NewGuid().ToString("N").Substring(0, 16);
            var folder = Path.Combine(uploadRoot, id);
            Directory.CreateDirectory(folder);
            var inputPath = Path.Combine(folder, "source" + ext);
            try
            {
                using (var target = new FileStream(inputPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await request.InputStream.CopyToAsync(target).ConfigureAwait(false);
                }
                var stat = new FileInfo(inputPath);
                if (stat.Length == 0) throw new BackendException("没有接收到文件内容", "EMPTY_UPLOAD", 400);
                var info = ProbeVideo(inputPath);
                var thumbDir = Path.Combine(folder, "thumbs");
                var thumbs = MakeThumbnails(inputPath, thumbDir, info.Duration, 12);
                var poster = Path.Combine(folder, "poster.jpg");
                var posterOk = MakePoster(inputPath, poster, info.Duration);
                var proxyPath = Path.Combine(folder, "preview.mp4");
                var video = new VideoItem
                {
                    Id = id,
                    InputPath = inputPath,
                    PreviewPath = info.PreviewFriendly ? inputPath : null,
                    ProxyPath = proxyPath,
                    Name = originalName,
                    Info = info,
                    ThumbPaths = thumbs,
                    PosterPath = posterOk ? poster : null,
                    ProxyPending = !info.PreviewFriendly,
                    ProxyStatus = info.PreviewFriendly ? "none" : "pending",
                    ProxyReady = false,
                    ProxyError = "",
                    Version = DateTime.Now.Ticks,
                };
                lock (stateLock) videos[id] = video;
                if (!info.PreviewFriendly)
                {
                    var ignored = Task.Run(() => EnsureProxyAsync(video, "import"));
                }
                SendJson(response, 200, new Dictionary<string, object>
                {
                    { "ok", true },
                    { "data", PublicVideo(video) },
                });
            }
            catch (BackendException)
            {
                TryDelete(folder);
                throw;
            }
            catch (Exception error)
            {
                TryDelete(folder);
                throw new BackendException("导入失败：" + error.Message, "IMPORT_FAILED", 500);
            }
        }

        private Dictionary<string, object> PublicVideo(VideoItem video)
        {
            var thumbs = new List<object>();
            if (video.ThumbPaths != null)
            {
                for (var i = 0; i < video.ThumbPaths.Length; i++)
                {
                    thumbs.Add(string.IsNullOrEmpty(video.ThumbPaths[i]) ? null : "/thumb/" + video.Id + "/" + i + "?v=" + video.Version);
                }
            }
            return new Dictionary<string, object>
            {
                { "id", video.Id },
                { "name", video.Name },
                { "path", video.InputPath },
                { "directory", Path.GetDirectoryName(video.InputPath) },
                { "duration", video.Info.Duration },
                { "width", video.Info.Width },
                { "height", video.Info.Height },
                { "displayWidth", video.Info.DisplayWidth },
                { "displayHeight", video.Info.DisplayHeight },
                { "fps", video.Info.Fps },
                { "codec", video.Info.Codec },
                { "audioCodec", video.Info.AudioCodec },
                { "hasAudio", video.Info.HasAudio },
                { "container", video.Info.Container },
                { "size", video.Info.Size },
                { "rotation", video.Info.Rotation },
                { "posterUrl", "/poster/" + video.Id + "?v=" + video.Version },
                { "thumbs", thumbs },
                { "previewUrl", video.ProxyPending ? null : "/media/" + video.Id + "?v=" + video.Version },
                { "proxyPending", video.ProxyPending },
                { "proxyStatus", video.ProxyStatus },
                { "proxyError", video.ProxyError ?? "" },
                { "usingProxy", video.ProxyReady && video.PreviewPath == video.ProxyPath },
            };
        }

        private async Task<Dictionary<string, object>> EnsureProxyAsync(VideoItem video, string reason)
        {
            if (video.ProxyReady)
            {
                return new Dictionary<string, object>
                {
                    { "ready", true },
                    { "url", "/media/" + video.Id + "?v=" + DateTime.Now.Ticks },
                };
            }
            if (video.ProxyStatus == "processing" && video.ProxyPending)
                return new Dictionary<string, object> { { "ready", false }, { "pending", true } };

            video.ProxyStatus = "processing";
            video.ProxyPending = true;
            video.ProxyError = "";
            Broadcast("proxy-progress", new Dictionary<string, object>
            {
                { "id", video.Id }, { "percent", 0 }, { "status", "processing" }, { "reason", reason },
            });
            var job = new FfmpegJob();
            try
            {
                await Task.Run(() => CreateProxy(video, job)).ConfigureAwait(false);
                video.PreviewPath = video.ProxyPath;
                video.ProxyPending = false;
                video.ProxyStatus = "ready";
                video.ProxyReady = true;
                video.Version += 1;
                Broadcast("proxy-progress", new Dictionary<string, object>
                {
                    { "id", video.Id }, { "status", "ready" }, { "percent", 100 },
                    { "url", "/media/" + video.Id + "?v=" + video.Version },
                });
                return new Dictionary<string, object>
                {
                    { "ready", true }, { "url", "/media/" + video.Id + "?v=" + video.Version },
                };
            }
            catch (BackendException error)
            {
                if (error.Code == "CANCELLED")
                    return new Dictionary<string, object> { { "ready", false }, { "cancelled", true } };
                video.ProxyStatus = "error";
                video.ProxyPending = true;
                video.ProxyError = error.Message;
                Broadcast("proxy-progress", new Dictionary<string, object>
                {
                    { "id", video.Id }, { "status", "error" }, { "percent", 0 }, { "message", error.Message },
                });
                return new Dictionary<string, object> { { "ready", false }, { "error", error.Message } };
            }
        }

        private void CreateProxy(VideoItem video, FfmpegJob job)
        {
            var info = video.Info;
            var maxWidth = 1280;
            var targetWidth = info.DisplayWidth;
            var targetHeight = info.DisplayHeight;
            if (targetWidth > maxWidth)
            {
                targetWidth = maxWidth;
                targetHeight = Even((maxWidth * info.DisplayHeight) / (double)info.DisplayWidth);
            }
            targetWidth = Even(targetWidth);
            targetHeight = Even(targetHeight);
            var last = 0L;
            var args = new[]
            {
                "-y", "-i", video.InputPath,
                "-map", "0:v:0", "-map", "0:a:0?",
                "-vf", "scale=" + targetWidth + ":" + targetHeight + ":flags=bicubic,setsar=1",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "27",
                "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", "-ac", "2",
                "-movflags", "+faststart", "-progress", "pipe:1", "-nostats",
                video.ProxyPath,
            };
            RunFfmpeg(args, job, info.Duration, delegate(double ratio)
            {
                var now = DateTime.Now.Ticks;
                if (now - last < TimeSpan.TicksPerMillisecond * 120 && ratio < 0.999) return;
                last = now;
                Broadcast("proxy-progress", new Dictionary<string, object>
                {
                    { "id", video.Id }, { "percent", (int)Math.Round(ratio * 100) },
                    { "status", "processing" }, { "reason", "auto" },
                });
            });
            var file = new FileInfo(video.ProxyPath);
            if (!file.Exists || file.Length < 1024)
                throw new BackendException("预览视频生成失败", "PROXY_FAILED");
        }

        private async Task EstimateAsync(HttpListenerContext context)
        {
            var body = ReadJsonBody(context.Request);
            var video = GetVideo(GetString(body, "videoId"));
            if (activeExport != null) throw new BackendException("正在导出，请稍后再估算", "BUSY_EXPORTING", 409);
            if (activeEstimate != null) { activeEstimate.Cancelled = true; Kill(activeEstimate); }
            var job = new FfmpegJob();
            activeEstimate = job;
            var tmp = Path.Combine(tmpRoot, "estimate-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            try
            {
                var result = await Task.Run(() => EstimateGif(video, body, job, tmp)).ConfigureAwait(false);
                SendJson(context.Response, 200, new Dictionary<string, object> { { "ok", true }, { "data", result } });
            }
            finally
            {
                if (activeEstimate == job) activeEstimate = null;
                TryDelete(tmp);
            }
        }

        private async Task ExportAsync(HttpListenerContext context)
        {
            var body = ReadJsonBody(context.Request);
            var video = GetVideo(GetString(body, "videoId"));
            if (activeExport != null) throw new BackendException("已有导出任务正在运行", "BUSY_EXPORTING", 409);
            if (activeEstimate != null) { activeEstimate.Cancelled = true; Kill(activeEstimate); activeEstimate = null; }
            var job = new FfmpegJob();
            activeExport = job;
            var tmp = Path.Combine(tmpRoot, "export-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            try
            {
                var result = await Task.Run(() => ExportGif(video, body, job, tmp)).ConfigureAwait(false);
                SendJson(context.Response, 200, new Dictionary<string, object> { { "ok", true }, { "data", result } });
            }
            catch (BackendException error)
            {
                if (error.Code == "CANCELLED")
                {
                    SendJson(context.Response, 200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "data", new Dictionary<string, object> { { "canceled", true } } },
                    });
                    return;
                }
                throw;
            }
            finally
            {
                if (activeExport == job) activeExport = null;
                TryDelete(tmp);
            }
        }

        private VideoItem GetVideo(string id)
        {
            VideoItem video;
            lock (stateLock) videos.TryGetValue(id ?? "", out video);
            if (video == null) throw new BackendException("视频已失效，请重新导入", "VIDEO_NOT_FOUND", 404);
            return video;
        }

        private Dictionary<string, object> EstimateGif(VideoItem video, Dictionary<string, object> input, FfmpegJob job, string tmpDir)
        {
            var opts = Normalize(input, video.Info);
            var duration = Math.Max(0.05, opts.End - opts.Start);
            var frames = Math.Max(2, Math.Min(2400, opts.Frames));
            var colors = Math.Max(2, Math.Min(256, opts.Colors));
            var dither = Math.Max(0, Math.Min(100, opts.Dither));
            var fps = frames / duration;
            var sampleFrames = frames;
            var exact = true;
            if (frames > 24 && duration > 1.4)
            {
                sampleFrames = Math.Max(6, Math.Min(12, (int)Math.Round(fps * 0.75)));
                sampleFrames = Math.Min(sampleFrames, frames);
                exact = sampleFrames >= frames;
            }
            var sampleDuration = exact ? duration : Math.Min(duration, sampleFrames / fps);
            var sampleStart = exact ? opts.Start : opts.Start + Math.Max(0, (duration - sampleDuration) / 2);
            var dims = OutputDimensions(video.Info, opts.SizePercent, opts.Crop);
            Directory.CreateDirectory(tmpDir);
            var palette = Path.Combine(tmpDir, "estimate-palette.png");
            var gif = Path.Combine(tmpDir, "estimate.gif");
            var readDuration = Math.Min(video.Info.Duration - sampleStart, sampleDuration + 2 / fps + 0.1);
            var seconds = Math.Max(0.05, readDuration).ToString("0.000", CultureInfo.InvariantCulture);
            var chain = BaseChain(fps, dims[0], dims[1], sampleFrames, opts.Crop);
            var paletteChain = chain + ",palettegen=max_colors=" + colors + ":stats_mode=diff";
            try
            {
                RunFfmpeg(new[]
                {
                    "-y", "-ss", sampleStart.ToString("0.000", CultureInfo.InvariantCulture), "-t", seconds,
                    "-i", video.InputPath, "-vf", paletteChain, "-frames:v", "1", palette,
                }, job, sampleDuration, null);
                var graph = BuildGraph(fps, dims[0], dims[1], sampleFrames, dither, opts.DitherAlgo, opts.Crop);
                RunFfmpeg(new[]
                {
                    "-y", "-ss", sampleStart.ToString("0.000", CultureInfo.InvariantCulture), "-t", seconds,
                    "-i", video.InputPath, "-i", palette, "-filter_complex", graph,
                    "-map", "[out]", "-loop", "0", "-an", "-f", "gif", gif,
                }, job, sampleDuration, null);
                var size = new FileInfo(gif).Length;
                if (size <= 0) throw new BackendException("采样编码结果为空", "ESTIMATE_EMPTY");
                var estimated = exact ? size : (long)Math.Round((double)size / sampleFrames * frames);
                return new Dictionary<string, object>
                {
                    { "estimatedBytes", estimated }, { "sampleBytes", size }, { "sampleFrames", sampleFrames },
                    { "totalFrames", frames }, { "exact", exact }, { "width", dims[0] }, { "height", dims[1] }, { "fps", fps },
                };
            }
            finally
            {
                TryDeleteFile(palette);
                TryDeleteFile(gif);
            }
        }

        private Dictionary<string, object> ExportGif(VideoItem video, Dictionary<string, object> input, FfmpegJob job, string tmpDir)
        {
            var opts = Normalize(input, video.Info);
            var duration = Math.Max(0.05, opts.End - opts.Start);
            var frames = Math.Max(2, Math.Min(2400, opts.Frames));
            var colors = Math.Max(2, Math.Min(256, opts.Colors));
            var dither = Math.Max(0, Math.Min(100, opts.Dither));
            var fps = frames / duration;
            var dims = OutputDimensions(video.Info, opts.SizePercent, opts.Crop);
            var loop = Math.Max(-1, Math.Min(65535, opts.Loop));
            Directory.CreateDirectory(tmpDir);
            var palette = Path.Combine(tmpDir, "palette.png");
            var tempGif = Path.Combine(tmpDir, "render-" + DateTime.Now.Ticks + ".gif");
            var readDuration = Math.Min(video.Info.Duration - opts.Start, duration + 2 / fps + 0.1);
            var seconds = Math.Max(0.05, readDuration).ToString("0.000", CultureInfo.InvariantCulture);
            var chain = BaseChain(fps, dims[0], dims[1], frames, opts.Crop);
            var paletteChain = chain + ",palettegen=max_colors=" + colors + ":stats_mode=diff";
            var last = 0L;
            try
            {
                RunFfmpeg(new[]
                {
                    "-y", "-ss", opts.Start.ToString("0.000", CultureInfo.InvariantCulture), "-t", seconds,
                    "-i", video.InputPath, "-vf", paletteChain, "-frames:v", "1", palette,
                }, job, duration, delegate(double ratio)
                {
                    var now = DateTime.Now.Ticks;
                    if (now - last < TimeSpan.TicksPerMillisecond * 80 && ratio < 0.999) return;
                    last = now;
                    Broadcast("export-progress", new Dictionary<string, object>
                    {
                        { "percent", 2 + ratio * 15 }, { "stage", "palette" }, { "elapsed", (duration * ratio) },
                    });
                });
                var graph = BuildGraph(fps, dims[0], dims[1], frames, dither, opts.DitherAlgo, opts.Crop);
                RunFfmpeg(new[]
                {
                    "-y", "-ss", opts.Start.ToString("0.000", CultureInfo.InvariantCulture), "-t", seconds,
                    "-i", video.InputPath, "-i", palette, "-filter_complex", graph,
                    "-map", "[out]", "-loop", loop.ToString(CultureInfo.InvariantCulture), "-an",
                    "-f", "gif", "-progress", "pipe:1", "-nostats", tempGif,
                }, job, duration, delegate(double ratio)
                {
                    var now = DateTime.Now.Ticks;
                    if (now - last < TimeSpan.TicksPerMillisecond * 80 && ratio < 0.999) return;
                    last = now;
                    Broadcast("export-progress", new Dictionary<string, object>
                    {
                        { "percent", 17 + ratio * 83 }, { "stage", "encode" }, { "elapsed", (duration * ratio) },
                    });
                });
                var info = new FileInfo(tempGif);
                if (!info.Exists || info.Length == 0) throw new BackendException("导出的 GIF 为空", "EXPORT_EMPTY");
                Directory.CreateDirectory(outputRoot);
                var baseName = SanitizeName(Path.GetFileNameWithoutExtension(video.Name));
                var outputPath = UniqueOutputPath(baseName);
                try { File.Move(tempGif, outputPath); }
                catch { File.Copy(tempGif, outputPath, true); TryDeleteFile(tempGif); }
                var outputId = Guid.NewGuid().ToString("N").Substring(0, 16);
                lock (stateLock)
                {
                    outputs[outputId] = new OutputItem { Path = outputPath, Name = Path.GetFileName(outputPath) };
                }
                var final = new FileInfo(outputPath);
                return new Dictionary<string, object>
                {
                    { "path", outputPath }, { "size", final.Length }, { "width", dims[0] }, { "height", dims[1] },
                    { "frames", frames }, { "fps", fps }, { "duration", duration },
                    { "previewUrl", "/api/outputs/" + outputId }, { "downloadUrl", "/api/outputs/" + outputId + "/download" },
                    { "fileName", Path.GetFileName(outputPath) }, { "directory", Path.GetDirectoryName(outputPath) },
                };
            }
            finally
            {
                TryDeleteFile(palette);
                TryDeleteFile(tempGif);
            }
        }

        private NormalizedOptions Normalize(Dictionary<string, object> input, VideoInfoData info)
        {
            var start = Math.Max(0, GetDouble(input, "start"));
            var end = Math.Max(start + 0.05, GetDouble(input, "end"));
            if (info != null && info.Duration > 0) end = Math.Min(info.Duration, end);
            return new NormalizedOptions
            {
                Start = start,
                End = end,
                Frames = Math.Max(2, Math.Min(2400, GetInt(input, "frames"))),
                Colors = Math.Max(2, Math.Min(256, GetInt(input, "colors"))),
                Dither = Math.Max(0, Math.Min(100, GetInt(input, "dither"))),
                SizePercent = Math.Max(5, Math.Min(100, GetDouble(input, "sizePercent"))),
                DitherAlgo = GetString(input, "ditherAlgo"),
                Loop = GetInt(input, "loop"),
                Crop = NormalizeCrop(info, input),
            };
        }

        private sealed class NormalizedOptions
        {
            public double Start;
            public double End;
            public int Frames;
            public int Colors;
            public int Dither;
            public double SizePercent;
            public string DitherAlgo;
            public int Loop;
            public CropData Crop;
        }

        private sealed class CropData
        {
            public int X;
            public int Y;
            public int Width;
            public int Height;
        }

        private CropData NormalizeCrop(VideoInfoData info, Dictionary<string, object> input)
        {
            object raw;
            var crop = input != null && input.TryGetValue("crop", out raw) ? raw as Dictionary<string, object> : null;
            var dw = Math.Max(2, info.DisplayWidth);
            var dh = Math.Max(2, info.DisplayHeight);
            if (crop == null) return new CropData { X = 0, Y = 0, Width = EvenFloor(dw), Height = EvenFloor(dh) };
            var w = Math.Max(0.02, Math.Min(1, GetDouble(crop, "width")));
            var h = Math.Max(0.02, Math.Min(1, GetDouble(crop, "height")));
            var x = Math.Max(0, Math.Min(1 - w, GetDouble(crop, "x")));
            var y = Math.Max(0, Math.Min(1 - h, GetDouble(crop, "y")));
            var px = Math.Max(0, Math.Min(dw - 2, (int)Math.Round(x * dw)));
            var py = Math.Max(0, Math.Min(dh - 2, (int)Math.Round(y * dh)));
            if (px % 2 != 0) px -= 1;
            if (py % 2 != 0) py -= 1;
            var pw = Even(w * dw);
            var ph = Even(h * dh);
            if (px + pw > dw) pw = EvenFloor(dw - px);
            if (py + ph > dh) ph = EvenFloor(dh - py);
            return new CropData { X = Math.Max(0, px), Y = Math.Max(0, py), Width = Math.Max(2, pw), Height = Math.Max(2, ph) };
        }

        private static int[] OutputDimensions(VideoInfoData info, double percent, CropData crop)
        {
            var cw = crop != null ? crop.Width : info.DisplayWidth;
            var ch = crop != null ? crop.Height : info.DisplayHeight;
            var safe = Math.Max(5, Math.Min(100, percent));
            var w = Even(cw * safe / 100.0);
            var h = Even(w * (double)ch / Math.Max(1, cw));
            return new[] { w, h };
        }

        private static string BaseChain(double fps, int width, int height, int frames, CropData crop)
        {
            var parts = new List<string>();
            if (crop != null) parts.Add("crop=" + Even(crop.Width) + ":" + Even(crop.Height) + ":" + crop.X + ":" + crop.Y);
            parts.Add("fps=" + fps.ToString("0.000000", CultureInfo.InvariantCulture));
            parts.Add("scale=" + width + ":" + height + ":flags=lanczos");
            parts.Add("setsar=1");
            parts.Add("format=rgb24");
            parts.Add("trim=end_frame=" + frames);
            parts.Add("setpts=PTS-STARTPTS");
            return string.Join(",", parts);
        }

        private static string BuildGraph(double fps, int width, int height, int frames, int dither, string algo, CropData crop)
        {
            var chain = BaseChain(fps, width, height, frames, crop);
            var safeAlgo = DitherAlgos.Contains(algo ?? "") ? algo : "sierra2_4a";
            var filter = safeAlgo == "bayer" ? "bayer:bayer_scale=2" : safeAlgo;
            var use = "paletteuse=dither=" + filter + ":diff_mode=rectangle";
            if (dither <= 0)
                return "[0:v]" + chain + "[x];[x][1:v]paletteuse=dither=none:diff_mode=rectangle[out]";
            if (dither >= 100)
                return "[0:v]" + chain + "[x];[x][1:v]" + use + "[out]";
            var opacity = (dither / 100.0).ToString("0.000", CultureInfo.InvariantCulture);
            return string.Join(";", new[]
            {
                "[0:v]" + chain + ",split=2[src][full]",
                "[1:v]split=3[p1][p2][p3]",
                "[src][p1]paletteuse=dither=none:diff_mode=rectangle[base]",
                "[full][p2]" + use + "[dithered]",
                "[base][dithered]blend=all_mode=normal:all_opacity=" + opacity + "[mixed]",
                "[mixed][p3]paletteuse=dither=none:diff_mode=rectangle[out]",
            });
        }

        private VideoInfoData ProbeVideo(string filePath)
        {
            var result = RunProcess(ffmpegPath, new[] { "-hide_banner", "-nostdin", "-i", filePath }, 30000, null, true);
            var text = result.Stderr ?? "";
            var durationMatch = Regex.Match(text, "Duration:\\s*(\\d+):(\\d+):(\\d+(?:\\.\\d+)?)");
            if (!durationMatch.Success)
                throw new BackendException("无法读取视频时长，暂不支持该文件", "NO_DURATION", 400, LastLine(text));
            var duration = int.Parse(durationMatch.Groups[1].Value) * 3600.0
                + int.Parse(durationMatch.Groups[2].Value) * 60.0
                + double.Parse(durationMatch.Groups[3].Value, CultureInfo.InvariantCulture);
            var lines = Regex.Split(text, "\\r?\\n");
            string videoLine = null;
            string audioLine = null;
            foreach (var line in lines)
            {
                if (videoLine == null && Regex.IsMatch(line, "Stream #\\d+:\\d+.*?Video:") &&
                    line.IndexOf("attached pic", StringComparison.OrdinalIgnoreCase) < 0)
                    videoLine = line;
                if (audioLine == null && Regex.IsMatch(line, "Stream #\\d+:\\d+.*?Audio:"))
                    audioLine = line;
            }
            if (videoLine == null)
                throw new BackendException("文件中没有可用的视频轨道，或该格式不被 FFmpeg 支持",
                    "NO_VIDEO_STREAM", 400, LastLine(text));
            var dims = Regex.Match(videoLine, "(?:^|,\\s)(\\d{2,5})x(\\d{2,5})(?:\\s|,|\\[)");
            if (!dims.Success)
                throw new BackendException("无法识别视频分辨率", "NO_DIMENSIONS", 400, videoLine);
            var codedWidth = int.Parse(dims.Groups[1].Value);
            var codedHeight = int.Parse(dims.Groups[2].Value);
            var sarMatch = Regex.Match(videoLine, "\\[SAR\\s+(\\d+):(\\d+)\\s+DAR");
            var sarNum = 1;
            var sarDen = 1;
            if (sarMatch.Success)
            {
                sarNum = int.Parse(sarMatch.Groups[1].Value);
                sarDen = int.Parse(sarMatch.Groups[2].Value);
            }
            var rotationMatch = Regex.Match(text, "rotation of\\s+(-?\\d+(?:\\.\\d+)?)\\s+degrees");
            var rotation = rotationMatch.Success ? double.Parse(rotationMatch.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var displayWidth = sarNum > 0 && sarDen > 0
                ? (int)Math.Round(codedWidth * (double)sarNum / sarDen)
                : codedWidth;
            var displayHeight = codedHeight;
            if (Math.Abs(rotation) % 180 >= 45)
            {
                var swap = displayWidth;
                displayWidth = displayHeight;
                displayHeight = swap;
            }
            var codecMatch = Regex.Match(videoLine, "Video:\\s*([a-zA-Z0-9_]+)");
            var codec = codecMatch.Success ? codecMatch.Groups[1].Value.ToLowerInvariant() : "unknown";
            var audioCodecMatch = audioLine != null ? Regex.Match(audioLine, "Audio:\\s*([a-zA-Z0-9_]+)") : Match.Empty;
            var audioCodec = audioCodecMatch.Success ? audioCodecMatch.Groups[1].Value.ToLowerInvariant() : null;
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            var container = ext.TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(container)) container = "VIDEO";
            HashSet<string> allowed;
            var previewFriendly = PreviewFriendly.TryGetValue(ext.TrimStart('.'), out allowed) && allowed.Contains(codec);
            return new VideoInfoData
            {
                Duration = duration,
                Width = codedWidth,
                Height = codedHeight,
                DisplayWidth = displayWidth,
                DisplayHeight = displayHeight,
                Rotation = rotation,
                Fps = ParseFps(videoLine),
                Codec = codec,
                AudioCodec = audioCodec,
                HasAudio = audioLine != null,
                Container = container,
                Extension = ext,
                Size = new FileInfo(filePath).Length,
                PreviewFriendly = previewFriendly,
            };
        }

        private string[] MakeThumbnails(string input, string dir, double duration, int count)
        {
            Directory.CreateDirectory(dir);
            var results = new string[count];
            var jobs = new List<Tuple<int, string, double>>();
            for (var i = 0; i < count; i++)
            {
                var output = Path.Combine(dir, "thumb-" + i.ToString("00") + ".jpg");
                jobs.Add(Tuple.Create(i, output, duration * ((i + 0.5) / count)));
            }
            var cursor = 0;
            var workers = new List<Task>();
            for (var w = 0; w < Math.Min(2, jobs.Count); w++)
            {
                workers.Add(Task.Run(delegate
                {
                    while (true)
                    {
                        int index;
                        lock (jobs)
                        {
                            if (cursor >= jobs.Count) return;
                            index = cursor++;
                        }
                        var job = jobs[index];
                        try
                        {
                            if (!File.Exists(job.Item2) || new FileInfo(job.Item2).Length < 100)
                                ExtractThumbnail(input, job.Item2, job.Item3, 240);
                            results[job.Item1] = job.Item2;
                        }
                        catch
                        {
                            results[job.Item1] = null;
                        }
                    }
                }));
            }
            Task.WaitAll(workers.ToArray());
            return results;
        }

        private bool MakePoster(string input, string output, double duration)
        {
            try
            {
                if (!File.Exists(output) || new FileInfo(output).Length < 100)
                    ExtractThumbnail(input, output, Math.Min(duration * 0.12, duration - 0.05), 720);
                return File.Exists(output);
            }
            catch { return false; }
        }

        private void ExtractThumbnail(string input, string output, double time, int width)
        {
            RunProcess(ffmpegPath, new[]
            {
                "-hide_banner", "-nostdin", "-loglevel", "error", "-y",
                "-ss", Math.Max(0, time).ToString("0.000", CultureInfo.InvariantCulture),
                "-i", input, "-frames:v", "1",
                "-vf", "scale=" + width + ":-2:flags=bilinear",
                "-q:v", "6", "-threads", "1", output,
            }, 45000, null, false);
        }

        private static double ParseFps(string videoLine)
        {
            var match = Regex.Match(videoLine, ",\\s*(\\d+(?:\\.\\d+)?)\\s+fps\\b");
            if (!match.Success) match = Regex.Match(videoLine, ",\\s*(\\d+(?:\\.\\d+)?)\\s+tbr\\b");
            if (!match.Success) return 30;
            double value;
            return double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && value > 0 ? value : 30;
        }

        private ProcessResult RunProcess(string file, string[] args, int timeoutMs, Action<double> onProgress, bool expectFailure)
        {
            return RunProcessInternal(file, args, timeoutMs, 0, onProgress, expectFailure, null);
        }

        private ProcessResult RunFfmpeg(string[] args, FfmpegJob job, double duration, Action<double> onProgress)
        {
            var full = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            full.AddRange(args);
            return RunProcessInternal(ffmpegPath, full.ToArray(), 0, duration, onProgress, false, job);
        }

        private ProcessResult RunProcessInternal(string file, string[] args, int timeoutMs, double duration, Action<double> onProgress, bool expectFailure, FfmpegJob job)
        {
            if (job != null && job.Cancelled) throw new BackendException("操作已取消", "CANCELLED", 400);
            var start = new ProcessStartInfo
            {
                FileName = file,
                Arguments = JoinArgs(args),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            var process = new Process { StartInfo = start };
            var stderr = new StringBuilder();
            var stdout = new StringBuilder();
            var stdoutBuffer = new StringBuilder();
            var stderrLock = new object();
            if (job != null) job.Process = process;
            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                stdout.AppendLine(e.Data);
                if (onProgress == null) return;
                var line = e.Data;
                var eq = line.IndexOf('=');
                if (eq < 0) return;
                var key = line.Substring(0, eq);
                var value = line.Substring(eq + 1);
                if (key == "out_time_us" || key == "out_time_ms")
                {
                    double micros;
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out micros) && micros >= 0)
                    {
                        var seconds = micros / 1000000.0;
                        if (duration > 0) onProgress(Math.Max(0, Math.Min(1, seconds / duration)));
                    }
                }
                else if (key == "progress" && value == "end" && duration > 0)
                {
                    onProgress(1);
                }
            };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                lock (stderrLock)
                {
                    stderr.AppendLine(e.Data);
                    if (stderr.Length > 16000) stderr.Remove(0, stderr.Length - 16000);
                }
            };
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (timeoutMs > 0)
                {
                    if (!process.WaitForExit(timeoutMs))
                    {
                        if (job != null) job.TimedOut = true;
                        KillProcess(process);
                        throw new BackendException("FFmpeg 处理超时", "FFMPEG_TIMEOUT", 500);
                    }
                }
                else process.WaitForExit();
                process.WaitForExit();
                if (job != null && job.Cancelled)
                    throw new BackendException("操作已取消", "CANCELLED", 400);
                if (process.ExitCode != 0 && !expectFailure)
                {
                    var detail = stderr.ToString().Trim();
                    var message = string.IsNullOrEmpty(detail) ? "FFmpeg 执行失败" : "FFmpeg 执行失败：" + LastLine(detail);
                    throw new BackendException(message, "FFMPEG_FAILED", 500, detail);
                }
                return new ProcessResult
                {
                    Code = process.ExitCode,
                    Stdout = stdout.ToString(),
                    Stderr = stderr.ToString(),
                };
            }
            catch (BackendException) { throw; }
            catch (Exception error)
            {
                throw new BackendException("FFmpeg 运行失败：" + error.Message, "FFMPEG_RUN_FAILED", 500);
            }
            finally
            {
                try { process.Dispose(); } catch { }
                if (job != null) job.Process = null;
            }
        }

        private static string JoinArgs(string[] args)
        {
            var list = new List<string>();
            foreach (var arg in args)
            {
                if (arg.IndexOf(' ') >= 0 || arg.IndexOf('"') >= 0 || arg.IndexOf('\\') >= 0)
                    list.Add("\"" + arg.Replace("\"", "\\\"") + "\"");
                else list.Add(arg);
            }
            return string.Join(" ", list.ToArray());
        }

        private static void Kill(FfmpegJob job)
        {
            try { if (job != null && job.Process != null) KillProcess(job.Process); }
            catch { }
        }

        private static void KillProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    var kill = new ProcessStartInfo
                    {
                        FileName = "taskkill",
                        Arguments = "/PID " + process.Id + " /T /F",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    using (var child = Process.Start(kill)) { if (child != null) child.WaitForExit(2000); }
                }
            }
            catch { }
        }

        private void ServeStatic(HttpListenerResponse response, string path)
        {
            if (path == "/") path = "/index.html";
            var relative = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(distRoot, relative));
            var rootFull = Path.GetFullPath(distRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                full = Path.Combine(distRoot, "index.html");
                relative = "index.html";
            }
            var ext = Path.GetExtension(full).ToLowerInvariant();
            var contentType = ext == ".html" ? "text/html; charset=utf-8"
                : ext == ".js" ? "application/javascript; charset=utf-8"
                : ext == ".css" ? "text/css; charset=utf-8"
                : ext == ".svg" ? "image/svg+xml"
                : ext == ".png" ? "image/png"
                : ext == ".jpg" || ext == ".jpeg" ? "image/jpeg"
                : "application/octet-stream";
            var bytes = File.ReadAllBytes(full);
            response.StatusCode = 200;
            response.ContentType = contentType;
            response.ContentLength64 = bytes.Length;
            response.Headers["Cache-Control"] = ext == ".html" ? "no-cache" : "public, max-age=31536000";
            if (response.OutputStream != null) response.OutputStream.Write(bytes, 0, bytes.Length);
            response.Close();
        }

        private async Task StreamFileAsync(HttpListenerRequest request, HttpListenerResponse response, string filePath, bool attachment, string downloadName)
        {
            if (!File.Exists(filePath))
                throw new BackendException("文件不存在", "FILE_NOT_FOUND", 404);
            var info = new FileInfo(filePath);
            var total = info.Length;
            long start = 0;
            long end = total - 1;
            var range = request.Headers["Range"];
            var partial = false;
            if (!string.IsNullOrEmpty(range))
            {
                var match = Regex.Match(range, "bytes=(\\d*)-(\\d*)");
                if (match.Success)
                {
                    if (!string.IsNullOrEmpty(match.Groups[1].Value)) long.TryParse(match.Groups[1].Value, out start);
                    if (!string.IsNullOrEmpty(match.Groups[2].Value)) long.TryParse(match.Groups[2].Value, out end);
                    if (start < 0) start = 0;
                    if (end >= total || end < start) end = total - 1;
                    partial = true;
                }
            }
            var length = Math.Max(0, end - start + 1);
            response.StatusCode = partial ? 206 : 200;
            response.ContentType = MimeFor(filePath);
            response.Headers["Accept-Ranges"] = "bytes";
            if (partial)
                response.Headers["Content-Range"] = "bytes " + start + "-" + end + "/" + total;
            if (attachment)
            {
                response.Headers["Content-Disposition"] = "attachment; filename=\"" + (downloadName ?? Path.GetFileName(filePath)) + "\"";
            }
            response.ContentLength64 = length;
            try
            {
                using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    stream.Seek(start, SeekOrigin.Begin);
                    var buffer = new byte[81920];
                    long remaining = length;
                    while (remaining > 0)
                    {
                        var read = await stream.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, remaining)).ConfigureAwait(false);
                        if (read <= 0) break;
                        await response.OutputStream.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                        remaining -= read;
                    }
                }
            }
            catch (HttpListenerException) { }
            catch (IOException) { }
            finally
            {
                try { response.Close(); } catch { }
            }
        }

        private static string MimeFor(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".gif") return "image/gif";
            if (ext == ".mp4" || ext == ".m4v") return "video/mp4";
            if (ext == ".webm") return "video/webm";
            if (ext == ".jpg" || ext == ".jpeg") return "image/jpeg";
            if (ext == ".png") return "image/png";
            return "application/octet-stream";
        }

        private void AddSseClient(HttpListenerResponse response)
        {
            response.StatusCode = 200;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers["Cache-Control"] = "no-cache";
            response.Headers["Connection"] = "keep-alive";
            response.SendChunked = true;
            var client = new SseClient { Response = response, Stream = response.OutputStream };
            lock (stateLock) sseClients.Add(client);
            WriteSse(client, ": connected\n\n");
        }

        private void Broadcast(string name, Dictionary<string, object> data)
        {
            var payload = "event: " + name + "\ndata: " + json.Serialize(data) + "\n\n";
            List<SseClient> clients;
            lock (stateLock) clients = sseClients.ToList();
            foreach (var client in clients)
            {
                try { WriteSse(client, payload); }
                catch
                {
                    lock (stateLock) sseClients.Remove(client);
                }
            }
        }

        private static void WriteSse(SseClient client, string payload)
        {
            lock (client.Sync)
            {
                var bytes = Encoding.UTF8.GetBytes(payload);
                client.Stream.Write(bytes, 0, bytes.Length);
                client.Stream.Flush();
            }
        }

        private Dictionary<string, object> ReadJsonBody(HttpListenerRequest request)
        {
            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
            {
                var text = reader.ReadToEnd();
                if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, object>();
                var parsed = json.Deserialize<Dictionary<string, object>>(text);
                return parsed ?? new Dictionary<string, object>();
            }
        }

        private void SendJson(HttpListenerResponse response, int status, Dictionary<string, object> payload)
        {
            var bytes = Encoding.UTF8.GetBytes(json.Serialize(payload));
            response.StatusCode = status;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            response.Headers["Cache-Control"] = "no-store";
            if (response.OutputStream != null) response.OutputStream.Write(bytes, 0, bytes.Length);
            response.Close();
        }

        private void TrySendError(HttpListenerResponse response, int status, string code, string message, string details)
        {
            try
            {
                SendJson(response, status, new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", new Dictionary<string, object>
                        {
                            { "code", code }, { "message", message }, { "details", details ?? "" },
                        }
                    },
                });
            }
            catch { }
        }

        private string UniqueOutputPath(string baseName)
        {
            var safe = SanitizeName(baseName);
            var candidate = Path.Combine(outputRoot, safe + ".gif");
            var index = 2;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(outputRoot, safe + "-" + index + ".gif");
                index += 1;
            }
            return candidate;
        }

        private static string SanitizeName(string name)
        {
            var safe = Regex.Replace(name ?? "video", "[<>:\"/\\\\|?*\\x00-\\x1f]", "_").Trim().TrimEnd('.');
            if (safe.Length > 80) safe = safe.Substring(0, 80);
            return string.IsNullOrEmpty(safe) ? "video" : safe;
        }

        private bool RevealPath(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                else
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
                }
                return true;
            }
            catch { return false; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { if (listener != null) listener.Stop(); } catch { }
            try { if (listener != null) listener.Close(); } catch { }
            if (activeExport != null) { activeExport.Cancelled = true; Kill(activeExport); }
            if (activeEstimate != null) { activeEstimate.Cancelled = true; Kill(activeEstimate); }
            lock (stateLock)
            {
                foreach (var client in sseClients.ToList())
                {
                    try { client.Response.Close(); } catch { }
                }
                sseClients.Clear();
            }
        }

        private static int Even(double value)
        {
            return Math.Max(2, (int)Math.Round(value / 2) * 2);
        }

        private static int EvenFloor(double value)
        {
            return Math.Max(2, (int)Math.Floor(value / 2) * 2);
        }

        private static string LastLine(string text)
        {
            var lines = Regex.Split(text ?? "", "\\r?\\n").Where(x => x.Length > 0).ToArray();
            return lines.Length == 0 ? "" : lines[lines.Length - 1].Substring(0, Math.Min(300, lines[lines.Length - 1].Length));
        }

        private static string FirstNonEmptyLine(string text)
        {
            var lines = Regex.Split(text ?? "", "\\r?\\n").Where(x => x.Trim().Length > 0).ToArray();
            return lines.Length == 0 ? "" : lines[0].Trim();
        }

        private static double GetDouble(Dictionary<string, object> data, string key)
        {
            object value;
            if (!data.TryGetValue(key, out value) || value == null) return 0;
            double result;
            return double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

        private static int GetInt(Dictionary<string, object> data, string key)
        {
            return (int)Math.Round(GetDouble(data, key));
        }

        private static string GetString(Dictionary<string, object> data, string key)
        {
            object value;
            return data.TryGetValue(key, out value) && value != null ? Convert.ToString(value) : "";
        }

        private static void TryDelete(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        private static void TryDeleteFile(string file)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { }
        }

        private sealed class ProcessResult
        {
            public int Code;
            public string Stdout;
            public string Stderr;
        }
    }
}
