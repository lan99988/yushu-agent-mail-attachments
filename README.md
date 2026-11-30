# Yushu Agent Mail 附件助手

在 Codex、WorkBuddy 或支持本地 MCP 的客户端里查找腾讯 Agent Mail 邮件，下载并解压附件，读取文档并标出出处。

支持 ZIP、RAR、7z（含常见加密包和嵌套压缩包），以及带文本的 PDF、DOCX、XLSX、CSV、TXT 和 Markdown。

## 安装

1. 从 [GitHub Releases](https://github.com/lan99988/yushu-agent-mail-attachments/releases) 下载适合电脑系统和架构的 ZIP，完整解压。
2. 安装并授权腾讯官方 `@tencent-qqmail/agently-cli`。换电脑后需在那台电脑扫码授权。
3. 按[安装说明](release/marketplace/README.md)接入 Codex、WorkBuddy 或其他本地 MCP 客户端。
4. 新开对话，例如「查找供应商的报价邮件，解压附件，对比单价和交期，并标出出处」。

Windows、macOS 和 Linux 都提供 x64 和 ARM64 安装包。Windows x64 已跑通端到端测试和真实邮箱查询。其余安装包已检查完整性和目标架构，尚未在对应系统上运行验证。

## 构建

需要 .NET 10 SDK。可用 `dotnet build -c Release` 构建源码。生成自包含安装包时，在 PowerShell 7 中运行：

```powershell
$sdk = (Get-Command dotnet).Source
$stage = Join-Path ([IO.Path]::GetTempPath()) 'yushu-agent-mail-attachments-build'
./tests/package.ps1 -Sdk $sdk -Scratch $stage
```

安装包位于 `$stage/releases`。源码中包含合成邮件测试、归档验证和打包检查。文件在本机下载、解压和读取，邮箱授权由官方 CLI 管理。依赖许可证见 [第三方声明](THIRD-PARTY-NOTICES.md)。
