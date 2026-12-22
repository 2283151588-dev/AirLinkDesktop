using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using QRCoder;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AirLink.Desktop;

public sealed class FileRow
{
    public string FullPath { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public string SizeText { get; init; } = "";
    public string ModifiedText { get; init; } = "";
}

public partial class MainWindow : Window
{
    private readonly string rootDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirLink");
    private string ReceiveDir => Path.Combine(rootDir, "Received");
    private string SendDir => Path.Combine(rootDir, "ToPhone");
    private IHost? host;
    private string? phoneUrl;
    private string accessKey = Guid.NewGuid().ToString("N");
    private readonly ObservableCollection<FileRow> rows = new();

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(ReceiveDir);
        Directory.CreateDirectory(SendDir);
        FilesGrid.ItemsSource = rows;
        Loaded += async (_, _) => { await StartServerAsync(); RefreshFiles(); };
        Closed += async (_, _) => { if (host is not null) await host.StopAsync(); };
    }

    private async Task StartServerAsync()
    {
        var ip = GetLocalIPv4();
        if (ip is null) { StatusText.Text = "未找到局域网 IPv4 地址"; return; }
        phoneUrl = $"http://{ip}:8765/?key={accessKey}";
        UrlText.Text = $"{ip}:8765";
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://0.0.0.0:8765");
            var app = builder.Build();
            app.MapGet("/", (HttpContext ctx) =>
            {
                if (!Authorized(ctx)) return Results.Content("<h3>连接无效，请重新扫描电脑上的二维码。</h3>", "text/html; charset=utf-8");
                return Results.Content(PhonePage, "text/html; charset=utf-8");
            });
            app.MapGet("/api/files", (HttpContext ctx) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                var files = Directory.EnumerateFiles(SendDir).Select(p => new { name = Path.GetFileName(p), size = new FileInfo(p).Length }).OrderBy(x => x.name);
                return Results.Json(files);
            });
            // Large video uploads must be streamed directly to disk. Do not use ReadFormAsync(),
            // which buffers multipart uploads and can fail for large iPhone videos.
            app.MapPost("/upload", async (HttpContext ctx) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(ctx.Request.ContentType) ||
                    !ctx.Request.ContentType.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest("需要 multipart/form-data");

                // Remove Kestrel's default request-body size cap for this local upload endpoint.
                var sizeFeature = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = null;

                var mediaType = MediaTypeHeaderValue.Parse(ctx.Request.ContentType);
                var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
                if (string.IsNullOrWhiteSpace(boundary)) return Results.BadRequest("缺少 multipart boundary");

                var reader = new MultipartReader(boundary, ctx.Request.Body);
                var saved = new List<string>();
                MultipartSection? section;
                while ((section = await reader.ReadNextSectionAsync(ctx.RequestAborted)) is not null)
                {
                    if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)) continue;
                    if (!string.Equals(disposition.DispositionType.Value, "form-data", StringComparison.OrdinalIgnoreCase)) continue;
                    var rawName = disposition.FileNameStar.HasValue ? disposition.FileNameStar.Value : disposition.FileName.Value;
                    if (string.IsNullOrWhiteSpace(rawName)) continue; // Ignore ordinary form fields.

                    var name = SafeName(rawName.Trim('"'));
                    var target = UniquePath(ReceiveDir, name);
                    try
                    {
                        await using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write,
                            FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await section.Body.CopyToAsync(stream, 1024 * 1024, ctx.RequestAborted);
                        saved.Add(name);
                        Dispatcher.Invoke(() => { Log($"手机 → 电脑：{name}"); RefreshFiles(); });
                    }
                    catch
                    {
                        try { if (File.Exists(target)) File.Delete(target); } catch { }
                        throw;
                    }
                }
                return Results.Json(new { ok = true, files = saved });
            });
            app.MapGet("/download/{name}", (HttpContext ctx, string name) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                var safe = SafeName(name);
                var path = Path.Combine(SendDir, safe);
                return File.Exists(path) ? Results.File(path, "application/octet-stream", safe) : Results.NotFound();
            });
            host = app;
            await host.StartAsync();
            StatusText.Text = "已就绪 · 等待 iPhone 连接";
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(phoneUrl, QRCodeGenerator.ECCLevel.Q);
            using var qr = new PngByteQRCode(data);
            var bytes = qr.GetGraphic(8);
            var image = new BitmapImage(); image.BeginInit(); image.StreamSource = new MemoryStream(bytes); image.CacheOption = BitmapCacheOption.OnLoad; image.EndInit(); image.Freeze(); QrImage.Source = image;
            PairText.Text = "扫码后可上传到电脑，也可下载电脑已添加的文件。首次连接请确认 Windows 防火墙允许 AirLink 使用专用网络。";
        }
        catch (Exception ex) { StatusText.Text = "启动失败：" + ex.Message; Log("服务启动失败：" + ex.Message); }
    }

    private bool Authorized(HttpContext ctx) => string.Equals(ctx.Request.Query["key"].ToString(), accessKey, StringComparison.Ordinal);
    private static string? GetLocalIPv4() => Dns.GetHostEntry(Dns.GetHostName()).AddressList.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))?.ToString();
    private static string SafeName(string name) { var value = Path.GetFileName(name).Trim(); foreach (var c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_'); return string.IsNullOrWhiteSpace(value) ? "upload.bin" : value; }
    private static string UniquePath(string dir, string name) { var path = Path.Combine(dir, name); if (!File.Exists(path)) return path; var stem = Path.GetFileNameWithoutExtension(name); var ext = Path.GetExtension(name); for (int i = 1; ; i++) { path = Path.Combine(dir, $"{stem} ({i}){ext}"); if (!File.Exists(path)) return path; } }

    private void RefreshFiles() { rows.Clear(); AddRows(SendDir, "发送到手机"); AddRows(ReceiveDir, "手机已接收"); CountText.Text = $"手机可下载：{Directory.GetFiles(SendDir).Length} 个 · 电脑已接收：{Directory.GetFiles(ReceiveDir).Length} 个"; }
    private void AddRows(string dir, string category) { foreach (var p in Directory.EnumerateFiles(dir).OrderByDescending(File.GetLastWriteTime)) { var f = new FileInfo(p); rows.Add(new FileRow { FullPath = p, Name = f.Name, Category = category, SizeText = FormatSize(f.Length), ModifiedText = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm") }); } }
    private static string FormatSize(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1024*1024 ? $"{bytes/1024d:0.0} KB" : bytes < 1024L*1024*1024 ? $"{bytes/1024d/1024:0.0} MB" : $"{bytes/1024d/1024/1024:0.00} GB";
    private void Log(string message) { LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}"); while (LogList.Items.Count > 100) LogList.Items.RemoveAt(LogList.Items.Count - 1); }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择要发送到 iPhone 的文件", Multiselect = true, CheckFileExists = true };
        if (dialog.ShowDialog() != true) return;
        foreach (var source in dialog.FileNames) { var target = UniquePath(SendDir, SafeName(Path.GetFileName(source))); File.Copy(source, target); Log($"已加入手机下载列表：{Path.GetFileName(target)}"); }
        RefreshFiles();
    }
    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItem is not FileRow row) { MessageBox.Show("请先在列表中选择一个文件。", "AirLink"); return; }
        if (MessageBox.Show($"确定删除文件？\n{row.Name}", "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { File.Delete(row.FullPath); Log("已删除：" + row.Name); RefreshFiles(); } catch (Exception ex) { MessageBox.Show(ex.Message, "删除失败"); }
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshFiles();
    private void OpenFolder_Click(object sender, RoutedEventArgs e) { Directory.CreateDirectory(rootDir); Process.Start(new ProcessStartInfo("explorer.exe", rootDir) { UseShellExecute = true }); }
    private void CopyUrl_Click(object sender, RoutedEventArgs e) { if (phoneUrl is not null) { Clipboard.SetText(phoneUrl); Log("已复制 iPhone 连接地址"); } }

    private const string PhonePage = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>AirLink</title>
<style>body{font:16px system-ui,-apple-system,sans-serif;max-width:620px;margin:24px auto;padding:0 16px;color:#20242b;background:#f4f6f9}h1{margin-bottom:4px}.sub{color:#687383;margin-top:0}.card{background:white;border-radius:16px;padding:18px;margin:16px 0;box-shadow:0 2px 12px #1720330c}button,.pick{display:inline-block;background:#267ef0;color:white;border:0;border-radius:10px;padding:12px 16px;font-size:16px;text-decoration:none}input[type=file]{display:block;margin:14px 0;width:100%}.file{padding:12px 0;border-bottom:1px solid #eee;display:flex;justify-content:space-between;gap:12px;align-items:center}.file a{white-space:nowrap}.muted{color:#748091;font-size:13px}#status{margin-top:12px;color:#176b39;white-space:pre-wrap}</style></head><body>
<h1>AirLink</h1><p class="sub">电脑与 iPhone 局域网无线快传</p>
<section class="card"><h2>发送文件到电脑</h2><p class="muted">选择照片、视频或文件，上传后会保存在电脑 AirLink 接收目录。</p><form id="up"><input id="files" type="file" name="files" multiple required><button type="submit">上传到电脑</button></form><div id="status"></div></section>
<section class="card"><h2>从电脑下载文件</h2><p class="muted">电脑端点击“添加文件并发送到手机”后，文件会显示在这里。</p><div id="list">正在加载…</div></section>
<script>const key=new URLSearchParams(location.search).get('key');const qs='?key='+encodeURIComponent(key);async function load(){try{let r=await fetch('/api/files'+qs);if(!r.ok)throw Error('连接失效，请重新扫码');let a=await r.json();let box=document.getElementById('list');box.innerHTML='';if(!a.length){box.textContent='电脑还没有添加待下载文件。';return}for(let f of a){let d=document.createElement('div');d.className='file';let n=document.createElement('span');n.textContent=f.name+' ('+(f.size/1024/1024).toFixed(2)+' MB)';let l=document.createElement('a');l.className='pick';l.textContent='下载';l.href='/download/'+encodeURIComponent(f.name)+qs;d.append(n,l);box.append(d)}}catch(e){document.getElementById('list').textContent=e.message}}document.getElementById('up').addEventListener('submit',async e=>{e.preventDefault();let s=document.getElementById('status');let f=document.getElementById('files').files;if(!f.length)return;s.textContent='正在上传…';let data=new FormData();for(let x of f)data.append('files',x);try{let r=await fetch('/upload'+qs,{method:'POST',body:data});if(!r.ok)throw Error('上传失败：'+r.status);let j=await r.json();s.textContent='上传完成：'+j.files.join('、');document.getElementById('up').reset()}catch(err){s.textContent=err.message}});load();</script></body></html>
""";
}
