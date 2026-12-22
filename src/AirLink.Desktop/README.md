# AirLink Desktop

全新 Windows WPF 桌面客户端，内置 ASP.NET Core 局域网传输服务。iPhone 使用 Safari 扫码连接。

## 当前功能
- Windows 原生桌面窗口（不是浏览器套壳）
- 自动生成局域网连接二维码，连接地址带随机会话密钥
- iPhone Safari 上传多个文件到电脑
- Windows 添加文件，供 iPhone 在 Safari 页面下载
- 桌面端统一查看发送/接收文件，刷新和删除选中文件
- 文件自动保存在 `%LOCALAPPDATA%\AirLink\Received` 与 `ToPhone`

## 构建
使用 GitHub Actions 的 `Build AirLink Windows Desktop` 工作流，或在 Windows 安装 .NET 8 SDK 后运行：

```powershell
dotnet publish src/AirLink.Desktop/AirLink.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

## 使用
1. 启动 AirLink.exe。
2. 允许 Windows 防火墙在专用网络通信。
3. iPhone 与电脑连接同一 Wi-Fi，使用相机扫描二维码。
4. 手机上传的文件出现在“手机已接收”；电脑添加的文件可在手机页面下载。

## 注意
- 目前为局域网传输，不支持蜂窝网络远程传输。
- 仅建议在可信的家庭/办公 Wi-Fi 中使用；不要将端口映射到公网。
- 当前提供源码和云构建配置，尚未在真实 Windows 设备上完成编译及传输实测。
