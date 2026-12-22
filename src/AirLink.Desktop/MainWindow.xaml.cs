using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using QRCoder;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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

public sealed class TransferState
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public long Total { get; set; }
    public long Bytes { get; set; }
    public string Status { get; set; } = "等待手机接收";
    public DateTime Updated { get; set; } = DateTime.Now;
    public double Percent => Total <= 0 ? 0 : Math.Clamp(Bytes * 100d / Total, 0, 100);
}
public sealed class ProgressUpdate { public long Bytes { get; set; } }

public partial class MainWindow : Window
{
    private readonly string rootDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AirLink");
    private string ReceiveDir => Path.Combine(rootDir, "Received");
    private string SendDir => Path.Combine(rootDir, "ToPhone");
    private IHost? host;
    private string? phoneUrl;
    private string accessKey = Guid.NewGuid().ToString("N");
    private readonly ObservableCollection<FileRow> rows = new();
    private readonly ConcurrentDictionary<string, TransferState> transfers = new();
    private readonly DispatcherTimer progressTimer;

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(ReceiveDir);
        Directory.CreateDirectory(SendDir);
        FilesGrid.ItemsSource = rows;
        progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        progressTimer.Tick += (_, _) => UpdateTransferDisplay();
        progressTimer.Start();
        Loaded += async (_, _) => { await StartServerAsync(); RefreshFiles(); };
        Closed += async (_, _) => { progressTimer.Stop(); if (host is not null) await host.StopAsync(); };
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
            app.MapGet("/", (HttpContext ctx) => !Authorized(ctx)
                ? Results.Content("<h3>连接无效，请重新扫描电脑上的二维码。</h3>", "text/html; charset=utf-8")
                : Results.Content(PhonePage, "text/html; charset=utf-8"));
            app.MapGet("/api/files", (HttpContext ctx) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                return Results.Json(Directory.EnumerateFiles(SendDir).Select(p => new { name = Path.GetFileName(p), size = new FileInfo(p).Length }));
            });
            app.MapGet("/api/jobs", (HttpContext ctx) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                var pending = transfers.Values.Where(t => t.Status == "等待手机接收" || t.Status == "正在接收").Select(t => new { id = t.Id, name = t.Name, size = t.Total }).ToArray();
                return Results.Json(pending);
            });
            app.MapPost("/api/start/{id}", (HttpContext ctx, string id) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                if (!transfers.TryGetValue(id, out var t)) return Results.NotFound();
                t.Status = "正在接收"; t.Updated = DateTime.Now;
                return Results.Ok();
            });
            app.MapPost("/api/progress/{id}", async (HttpContext ctx, string id) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                if (!transfers.TryGetValue(id, out var t)) return Results.NotFound();
                var update = await ctx.Request.ReadFromJsonAsync<ProgressUpdate>();
                if (update is not null) { t.Bytes = Math.Clamp(update.Bytes, 0, t.Total); t.Status = "正在接收"; t.Updated = DateTime.Now; }
                return Results.Ok();
            });
            app.MapPost("/api/complete/{id}", (HttpContext ctx, string id) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                if (!transfers.TryGetValue(id, out var t)) return Results.NotFound();
                t.Bytes = t.Total; t.Status = "已完成"; t.Updated = DateTime.Now;
                return Results.Ok();
            });
            app.MapGet("/download/{id}", (HttpContext ctx, string id) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                if (!transfers.TryGetValue(id, out var t)) return Results.NotFound();
                var path = Path.Combine(SendDir, SafeName(t.Name));
                return File.Exists(path) ? Results.File(path, "application/octet-stream", t.Name, enableRangeProcessing: true) : Results.NotFound();
            });
            app.MapPost("/upload", async (HttpContext ctx) =>
            {
                if (!Authorized(ctx)) return Results.Unauthorized();
                if (!ctx.Request.HasFormContentType) return Results.BadRequest("需要 multipart/form-data");
                var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
                var saved = new List<string>();
                foreach (var file in form.Files)
                {
                    if (file.Length == 0) continue;
                    var name = SafeName(file.FileName); var target = UniquePath(ReceiveDir, name);
                    await using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await file.CopyToAsync(stream, ctx.RequestAborted); saved.Add(Path.GetFileName(target));
                    Dispatcher.Invoke(() => { Log($"手机 → 电脑：{Path.GetFileName(target)}"); RefreshFiles(); });
                }
                return Results.Json(new { ok = true, files = saved });
            });
            host = app;
            await host.StartAsync();
            StatusText.Text = "已就绪 · 等待 iPhone 连接";
            using var generator = new QRCodeGenerator(); using var data = generator.CreateQrCode(phoneUrl, QRCodeGenerator.ECCLevel.Q); using var qr = new PngByteQRCode(data);
            var bytes = qr.GetGraphic(8); var image = new BitmapImage(); image.BeginInit(); image.StreamSource = new MemoryStream(bytes); image.CacheOption = BitmapCacheOption.OnLoad; image.EndInit(); image.Freeze(); QrImage.Source = image;
            PairText.Text = "扫码后，电脑添加的文件会自动推送到此 Safari 页面；手机也可上传文件到电脑。请保持页面打开并使用同一 Wi-Fi。";
        }
        catch (Exception ex) { StatusText.Text = "启动失败：" + ex.Message; Log("服务启动失败：" + ex.Message); }
    }

    private bool Authorized(HttpContext ctx) => string.Equals(ctx.Request.Query["key"].ToString(), accessKey, StringComparison.Ordinal);
    private static string? GetLocalIPv4() => Dns.GetHostEntry(Dns.GetHostName()).AddressList.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))?.ToString();
    private static string SafeName(string name) { var value = Path.GetFileName(name).Trim(); foreach (var c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_'); return string.IsNullOrWhiteSpace(value) ? "upload.bin" : value; }
    private static string UniquePath(string dir, string name) { var path = Path.Combine(dir, name); if (!File.Exists(path)) return path; var stem = Path.GetFileNameWithoutExtension(name); var ext = Path.GetExtension(name); for (int i = 1; ; i++) { path = Path.Combine(dir, $"{stem} ({i}){ext}"); if (!File.Exists(path)) return path; } }
    private void RefreshFiles() { rows.Clear(); AddRows(SendDir, "发送到手机"); AddRows(ReceiveDir, "手机已接收"); CountText.Text = $"待发送/已发送：{Directory.GetFiles(SendDir).Length} 个 · 电脑已接收：{Directory.GetFiles(ReceiveDir).Length} 个"; }
    private void AddRows(string dir, string category) { foreach (var p in Directory.EnumerateFiles(dir).OrderByDescending(File.GetLastWriteTime)) { var f = new FileInfo(p); rows.Add(new FileRow { FullPath = p, Name = f.Name, Category = category, SizeText = FormatSize(f.Length), ModifiedText = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm") }); } }
    private static string FormatSize(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1024*1024 ? $"{bytes/1024d:0.0} KB" : bytes < 1024L*1024*1024 ? $"{bytes/1024d/1024:0.0} MB" : $"{bytes/1024d/1024/1024:0.00} GB";
    private void Log(string message) { LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}"); while (LogList.Items.Count > 100) LogList.Items.RemoveAt(LogList.Items.Count - 1); }
    private void UpdateTransferDisplay()
    {
        var active = transfers.Values.Where(t => t.Status != "已完成").OrderByDescending(t => t.Updated).FirstOrDefault()
            ?? transfers.Values.OrderByDescending(t => t.Updated).FirstOrDefault();
        if (active is null) { TransferText.Text = "等待传输任务"; TransferBar.Value = 0; return; }
        TransferBar.Value = active.Percent;
        TransferText.Text = $"{active.Name}  ·  {active.Status}  ·  {active.Percent:0.0}%  ({FormatSize(active.Bytes)} / {FormatSize(active.Total)})";
        if (active.Status == "已完成") { LogOnce(active); }
    }
    private readonly HashSet<string> loggedCompleted = new();
    private void LogOnce(TransferState t) { if (loggedCompleted.Add(t.Id)) { Log($"手机已接收：{t.Name}（100%）"); RefreshFiles(); } }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择要自动发送到 iPhone 的文件", Multiselect = true, CheckFileExists = true };
        if (dialog.ShowDialog() != true) return;
        foreach (var source in dialog.FileNames)
        {
            var target = UniquePath(SendDir, SafeName(Path.GetFileName(source))); File.Copy(source, target);
            var id = Guid.NewGuid().ToString("N"); transfers[id] = new TransferState { Id = id, Name = Path.GetFileName(target), Total = new FileInfo(target).Length };
            Log($"已加入自动发送队列：{Path.GetFileName(target)}");
        }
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
<style>body{font:16px system-ui,-apple-system,sans-serif;max-width:620px;margin:24px auto;padding:0 16px;color:#20242b;background:#f4f6f9}h1{margin-bottom:4px}.sub{color:#687383;margin-top:0}.card{background:white;border-radius:16px;padding:18px;margin:16px 0;box-shadow:0 2px 12px #1720330c}button,.pick{display:inline-block;background:#267ef0;color:white;border:0;border-radius:10px;padding:12px 16px;font-size:16px;text-decoration:none}input[type=file]{display:block;margin:14px 0;width:100%}.file{padding:12px 0;border-bottom:1px solid #eee}.muted{color:#748091;font-size:13px}.track{height:12px;background:#e8edf4;border-radius:20px;overflow:hidden;margin:10px 0}.fill{height:100%;width:0;background:#267ef0;transition:width .15s}#status{margin-top:12px;color:#176b39;white-space:pre-wrap}.job{padding:12px 0;border-bottom:1px solid #eee}</style></head><body>
<h1>AirLink</h1><p class="sub">电脑与 iPhone 局域网无线快传</p>
<section class="card"><h2>电脑 → 手机</h2><p class="muted">电脑添加文件后，这里会自动开始接收。请保持 Safari 页面打开；iOS 可能会接管文件保存或显示系统提示。</p><div id="jobs">正在等待电脑发送文件…</div></section>
<section class="card"><h2>手机 → 电脑</h2><p class="muted">选择照片、视频或文件，上传后会保存在电脑 AirLink 接收目录。</p><form id="up"><input id="files" type="file" name="files" multiple required><button type="submit">上传到电脑</button></form><div id="uploadStatus"></div></section>
<script>
const key=new URLSearchParams(location.search).get('key'),qs='?key='+encodeURIComponent(key),seen=new Set(),active=new Set();
const fmt=n=>n<1048576?(n/1024).toFixed(0)+' KB':(n/1048576).toFixed(1)+' MB';
function makeJob(job){const d=document.createElement('div');d.className='job';const title=document.createElement('div');title.textContent=job.name+' · '+fmt(job.size);const label=document.createElement('div');label.className='muted';label.textContent='准备接收…';const track=document.createElement('div');track.className='track';const fill=document.createElement('div');fill.className='fill';track.append(fill);d.append(title,label,track);document.getElementById('jobs').prepend(d);return {label,fill};}
async function receive(job){if(active.has(job.id))return;active.add(job.id);const ui=makeJob(job);try{await fetch('/api/start/'+job.id+qs,{method:'POST'});const r=await fetch('/download/'+job.id+qs);if(!r.ok)throw Error('电脑文件读取失败');const total=Number(r.headers.get('Content-Length'))||job.size,reader=r.body.getReader(),chunks=[];let got=0,lastPost=0;while(true){const {done,value}=await reader.read();if(done)break;chunks.push(value);got+=value.byteLength;const pct=Math.min(100,got/total*100);ui.fill.style.width=pct+'%';ui.label.textContent=`正在接收 ${pct.toFixed(1)}% · ${fmt(got)} / ${fmt(total)}`;if(got-lastPost>=1024*1024||got===total){lastPost=got;fetch('/api/progress/'+job.id+qs,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({bytes:got})}).catch(()=>{});}}
const blob=new Blob(chunks,{type:'application/octet-stream'}),url=URL.createObjectURL(blob),a=document.createElement('a');a.href=url;a.download=job.name;document.body.append(a);a.click();a.remove();setTimeout(()=>URL.revokeObjectURL(url),60000);await fetch('/api/complete/'+job.id+qs,{method:'POST'});ui.fill.style.width='100%';ui.label.textContent='100% · 接收完成，Safari 正在保存文件';
}catch(e){ui.label.textContent='接收失败：'+e.message+'。请保持页面打开后重新扫码。';}finally{active.delete(job.id);}}
async function poll(){try{const r=await fetch('/api/jobs'+qs);if(!r.ok)throw Error();const jobs=await r.json();for(const j of jobs){if(!seen.has(j.id)){seen.add(j.id);receive(j);}}}catch(e){document.getElementById('jobs').textContent='连接中断，请确认电脑 AirLink 正在运行并重新扫码。';}}
setInterval(poll,1500);poll();
document.getElementById('up').addEventListener('submit',async e=>{e.preventDefault();const s=document.getElementById('uploadStatus'),files=document.getElementById('files').files;if(!files.length)return;const data=new FormData();for(const f of files)data.append('files',f);const xhr=new XMLHttpRequest();xhr.open('POST','/upload'+qs);xhr.upload.onprogress=e=>{if(e.lengthComputable)s.textContent='上传到电脑 '+(e.loaded/e.total*100).toFixed(1)+'%';};xhr.onload=()=>{if(xhr.status>=200&&xhr.status<300){s.textContent='上传完成';document.getElementById('up').reset();}else s.textContent='上传失败：'+xhr.status;};xhr.onerror=()=>s.textContent='网络连接失败';xhr.send(data);});
</script></body></html>
""";
}
