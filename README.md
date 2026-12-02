# 琢言 · Verbic

> 如切如磋，如琢如磨。 · Speak naturally. Write clearly.

琢言是 Windows 和 macOS 上的语音输入工具：按下快捷键说话，说完后文字会输入到当前光标处；输入受阻时，结果会留在卡片里供你复制。默认的自然成文会清理无意义的语气词、纠正明显听错的词。聊天、写邮件、写文档都能用。

**[下载最新版](https://github.com/mrlitong/verbic/releases/latest)**　[安装与使用指南](https://my.feishu.cn/docx/IlkddoDrgonAwnxOLaFcrnUCncd)

Mac 用户选择 Apple 芯片 DMG，拖入“应用程序”。Windows 用户双击 64 位 MSI，安装完成后琢言会自动打开，以后从开始菜单打开。已经使用旧版的用户先退出琢言，手动安装带自动更新的版本一次。

## 为什么开源

琢言采用云端识别，所以真正的问题是：你说的话交给谁。琢言用你自己申请的阿里云百炼 API Key，客户端直连阿里云的模型服务；没有账号系统，没有遥测，作者不设任何中转服务器。

开源是为了让你能自己核对这一点：读源码，或者从源码编译一份自己用。

## 你的数据去哪里

- **软件更新**：正式版默认启动时和运行期间约每天一次匿名访问 GitHub。手动检查也会访问 GitHub，发现新版后从 GitHub Release 及其下载 CDN 获取对应安装包。GitHub 可见 IP、访问时间与文件名。更新请求不携带录音、文字、词典、API Key 或诊断数据。在设置的「软件更新」中关闭「自动检查更新」后不再自动访问 GitHub，只在你手动检查时访问；已下载的更新仍可离线安装。开发版不接入公开更新。
- **更新验签**：客户端用内置发布公钥验证清单和安装包。公开 Release 中的更新指令或下载内容遭篡改、签名或摘要不符时拒绝安装。整个 GitHub 账号连同有权调用签名工具的自托管执行机一起失守，超出此保证范围。

- **录音**：发给你配置的阿里云百炼（北京地域）做语音识别，个人词典里的词作为识别热词一起发送。允许保存历史时，录音会在本机暂存，以便识别失败后重试，成功后删除。
- **测试连接**：在设置里点「测试并保存」会访问百炼，可能产生少量费用。逐句模式测试语音识别连接，整段模式发送约一秒静音，文本模型用固定短句测试。所有连接测试均不采集麦克风，不发送个人词典或历史转录。
- **自然成文**（默认开启）：整段识别时，识别原文和本机选出的最多 64 个候选词条会发给同一厂商的文本模型校对，候选里可能包含本次没有匹配到的英文或中英混合词条。关闭后直接使用识别原文。流式输出时，这个开关只控制识别服务自带的去口语词参数。
- **上下文增强**（默认关闭）：开启后，最近 5 条未过期的成功转录（每条最多取前 400 个字符）会作为参考文字随识别请求发送。
- **API Key**：保存在本机系统凭据里（Windows 凭据管理器 / macOS 钥匙串），不写日志，不进入备份。
- **历史记录**：历史文件保存在本机，默认保留 7 天，可以调整期限或选择不保存。手动导出的加密备份包含历史和词典，可选择是否包含待重试的录音，不包含 API Key。
- **本地诊断**：记录各环节耗时、次数、配置类别和文字送入的目标软件名称，不包含转录正文、音频、词典、剪贴板和密钥；诊断包由你自己决定是否导出、发给谁。

## 从源码构建

需要：

- .NET 10 SDK：10.0.100 或更新的 10.0.x 版本（见 `global.json`，只装更高主版本的 SDK 不满足要求）
- macOS：Apple 芯片的 Mac，系统需能运行 .NET 10 SDK，并安装 Xcode 命令行工具（`xcode-select --install`，Swift 5.9 或更新）。构建出的应用支持 macOS 13 及以上。
- Windows：.NET 10 支持的 64 位 Windows 10 / 11

**macOS**（在仓库根目录运行）：

```sh
tools/build-mac-app.sh
```

得到 `build/mac-app/Verbic.app`，拖进「应用程序」即可。签名规则：钥匙串里有一张有效的 Developer ID Application 证书时自动使用；有多张时，用环境变量 `VERBIC_CODESIGN_IDENTITY` 指定其中一张的 SHA-1；没有证书时使用本机临时签名（ad hoc），构建出的应用只适合在你自己的 Mac 上运行。第一次打开时按引导开启麦克风、输入监控和辅助功能权限；ad hoc 签名每次重新构建都会变化，系统可能要求重新授权。

**Windows**（在仓库根目录的 PowerShell 中运行）：

```powershell
powershell -ExecutionPolicy Bypass -File .\tools\build-windows.ps1 -Publish
```

得到 `%LOCALAPPDATA%\Verbic\app\Verbic.exe`。这是自包含程序，不需要另装 .NET 运行时；`Verbic.exe` 旁边的几个原生库也是程序的一部分，移动或分发时请保留整个目录。也可以用 `-OutputDirectory <绝对路径>` 指定输出位置。

## 项目结构

| 目录 | 内容 |
|---|---|
| `desktop/Verbic.Core` | 业务核心：录音、识别、成文、文字送入流程、历史与设置，不依赖任何平台 |
| `desktop/Verbic.App` | 两端共用的 Avalonia 界面 |
| `desktop/Verbic`、`desktop/Verbic.Mac` | Windows 与 macOS 的可执行程序 |
| `desktop/Verbic.Windows.Native`、`desktop/Verbic.Mac.Native` | 两端的原生能力（快捷键、文字送入、麦克风、凭据等） |
| `tests/` | 回归测试 |
| `tools/` | 构建与打包脚本、图标素材 |

## 许可证

项目代码采用 [MIT 许可证](LICENSE)。第三方依赖的归属与许可见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) 和 `licenses/`。
