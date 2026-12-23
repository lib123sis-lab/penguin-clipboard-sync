# Seesea Windows 0.78

[下载 Windows x64 客户端](https://github.com/lib123sis-lab/penguin-clipboard-sync/releases/download/v0.78/Seesea-Windows-x64.exe) · [查看版本说明与源码](https://github.com/lib123sis-lab/penguin-clipboard-sync/releases/tag/v0.78)

适用于 Windows 10 版本 2004 及以上和 Windows 11 x64。客户端内含 .NET 8 运行时，关闭旧版后直接运行 EXE。此文件未使用 Authenticode 签名。

手机与电脑接入同一局域网，在 Seesea 的多端互联页面选择附近设备，按接收端提示确认传输。可发送文字、图片和文件。在最近文件里可以直接打开所在文件夹。

## 校验

文件大小为 79,717,326 字节。SHA-256 为 `f7ea180eccbfb1bdc2a27c97eb6d517000cdd2d7510c8a29a71d6472cb3713bb`。

```powershell
Get-FileHash .\Seesea-Windows-x64.exe -Algorithm SHA256
```

## 构建与自检

本版使用 Windows x64 和 .NET SDK 8.0.428，内置运行时 8.0.34。在仓库根目录打开 PowerShell，运行以下命令。

```powershell
dotnet publish .\desktop\clipboard-sync\standalone\PenguinClipboardSync.csproj -c Release -r win-x64 --self-contained true -p:ContinuousIntegrationBuild=true -o .\out
Rename-Item .\out\PenguinClipboardSync.exe Seesea-Windows-x64.exe
$test = Start-Process .\out\Seesea-Windows-x64.exe -ArgumentList '--self-check=selfcheck.txt' -Wait -PassThru
$test.ExitCode
Get-Content .\selfcheck.txt
```

自检使用临时状态目录和本地模拟设备，覆盖收发文件、校验、冲突处理与重试等路径。跨设备互传和手机热点仍需在真实设备上验证。

客户端源码按 LGPL-2.1-or-later 发布，见 [LICENSE](LICENSE)。.NET 及第三方许可声明位于 [licenses](desktop/clipboard-sync/standalone/licenses)。

