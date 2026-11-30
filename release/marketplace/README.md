# Agent Mail 附件助手

本地 stdio MCP 助手，提供 `find_mail`、`inspect_attachments` 和 `read_extracted_file`。安装目标为本机 Codex、Windows WorkBuddy，以及能启动本地 stdio MCP 进程的客户端。

## 发布目录

```text
marketplace/
├── .agents/plugins/marketplace.json
├── README.md
├── setup.mjs
└── plugins/agent-mail-attachments/
    ├── plugin.json
    ├── mcp.json
    ├── .codex-plugin/plugin.json
    ├── skills/agent-mail-attachments/SKILL.md
    └── server/                       # 放入同一目标平台的完整发布输出
        ├── agent-mail-attachments[.exe]
        └── 随附的 DLL 和 runtime 文件
```

每个平台使用一份 .NET 10 self-contained 发布输出。将整份输出放在 `server/`，保持 executable 与随附的 DLL 和 runtime 文件相邻。启动入口为一个原生可执行文件，目标电脑无需另装 .NET 10 runtime。复制 marketplace 时保留 `.agents/` 和 `.codex-plugin/`。

| 目标系统 | x64 | ARM64 | 服务入口 |
| --- | --- | --- | --- |
| Windows | `win-x64` | `win-arm64` | `agent-mail-attachments.exe` |
| macOS | `osx-x64` | `osx-arm64` | `agent-mail-attachments` |
| Linux | `linux-x64` | `linux-arm64` | `agent-mail-attachments` |

macOS 和 Linux 请保留可执行权限，如解压时丢失，可运行 `chmod +x ./plugins/agent-mail-attachments/server/agent-mail-attachments`。Linux 两项使用常规 glibc 目标。选择与本机系统和 CPU 对应的发布目录。 [.NET RID 目录](https://learn.microsoft.com/dotnet/core/rid-catalog)

## 安装 Agent Mail CLI 并授权

在运行助手的电脑上，用同一个操作系统用户安装官方 CLI 并授权。准备 Node.js 20 或更新版本运行 `setup.mjs` 和 npm。

```sh
npm install -g @tencent-qqmail/agently-cli
export AGENTLY_WORKSPACE=agent-mail-attachments
agently-cli auth login
agently-cli auth status
agently-cli +me
```

如果需要换一台电脑或手机扫码，在助手电脑启动 `agently-cli auth login` 并保持命令运行。用可信设备打开这次登录生成的官方验证地址，按页面提示扫码或输入设备码，回到助手电脑等待登录完成，再用 `auth status` 和 `+me` 验证。凭据存放在助手电脑当前用户的系统凭据存储中。安装到另一台运行助手的电脑时，在那台电脑重新发起登录。

## 设置路径和检查健康状态

在 marketplace 根目录打开终端。按需设置以下绝对路径，再运行 `node setup.mjs doctor`。

| 变量 | 值 |
| --- | --- |
| `AGENTLY_CLI_PATH` | 官方 Agent Mail 原生可执行文件。例如 Windows 的 `agently-cli.exe`。npm 生成的 `.cmd`、`.ps1` 和 JS 启动器不适用。 |
| `AGENTLY_WORKSPACE` | 邮箱的本机授权配置名。新安装默认使用 `agent-mail-attachments`。已有授权时可填 `auth status` 返回的配置名，例如 `codex`。 |
| `AGENTLY_NODE_PATH` | 可选，指定 `node.exe` 或 `node` 的绝对路径。 |

官方 npm 包将原生程序安装在相应平台的子包内。可从 `npm root -g` 找到 `@tencent-qqmail/agently-cli` 下的 `scripts/run.js`，让已安装的官方启动器返回它选择的原生程序路径。以下命令适用于包含 `getBinaryPath()` 的官方 CLI（已核对 1.0.18）。

Windows PowerShell

```powershell
$launcher = Join-Path (npm root -g) '@tencent-qqmail/agently-cli/scripts/run.js'
$env:AGENTLY_CLI_PATH = node -e 'console.log(require(process.argv[1]).getBinaryPath())' $launcher
$env:AGENTLY_WORKSPACE = 'agent-mail-attachments'
agently-cli auth status
# 首次授权时运行 agently-cli auth login
node ./setup.mjs doctor --online
```

macOS / Linux

```sh
launcher="$(npm root -g)/@tencent-qqmail/agently-cli/scripts/run.js"
export AGENTLY_CLI_PATH="$(node -e 'console.log(require(process.argv[1]).getBinaryPath())' "$launcher")"
export AGENTLY_WORKSPACE=agent-mail-attachments
node ./setup.mjs doctor --online
```

同一电脑上的客户端使用同一个授权配置名，才能共享该配置的授权。如果官方版本更改启动器，可从对应 `@tencent-qqmail/agently-cli-<platform>-<arch>` 子包的 `bin/` 直接定位原生程序。`doctor` 可直接作为服务入口的子命令调用。MCP 启动使用 `serve` 或省略参数，stdout 留给 MCP 协议。

## Codex 本机安装

在 marketplace 根目录执行以下命令。先放好 `server/` 的发布文件，让 Codex 安装时将它们与技能一起复制进缓存。

```sh
codex plugin marketplace add .
codex plugin add agent-mail-attachments@agent-mail-local
node ./setup.mjs codex
```

将最后一条命令输出的 `[mcp_servers.agent-mail-attachments]` 配置段合并到 Codex 用户 `~/.codex/config.toml`。已有同名段时更新该段。生成的绝对路径指向此 marketplace 下的 `server/`，并携带当前终端中已设置的路径变量。重启本机 Codex 或开启新会话后，确认附件助手技能和三个 MCP 工具可用。

可移植 `mcp.json` 使用字面量 `${PLUGIN_ROOT}`，由支持该规则的插件宿主解析。Windows 上用 Codex CLI 0.146.0 测得，此版本能安装并发现插件，但会把该命令里的 token 原样传给启动器。上面的同名 TOML 条目会覆盖插件自带的启动配置，已用本地测试进程验证可启动并传入环境变量。升级或移动发布目录后，重新生成该配置段。 [Codex 插件构建指南](https://developers.openai.com/codex/plugins/build) · [Codex MCP 配置](https://developers.openai.com/codex/mcp)

注册 marketplace 后，也可在桌面端的 `Agent Mail 本地工具` marketplace 安装 `Agent Mail 附件助手`，然后使用同一段用户 MCP 配置。GitHub 仅作为参考，本机安装使用上述目录。

## Windows WorkBuddy 安装

先退出 WorkBuddy。在已设置路径变量的 PowerShell 中，从 marketplace 根目录运行以下命令。

```powershell
node ./setup.mjs workbuddy
```

脚本按本机实测的 `mcpServers` 结构更新 `$env:USERPROFILE/.workbuddy/mcp.json`。只替换 `agent-mail-attachments` 条目，保留其他配置。首次安装会创建配置文件，修改已有文件前会在同目录保存原件 `mcp.json.<时间和唯一标识>.bak`。配置已一致时不会重写或新建备份。无效 JSON 会保留原样。重新打开 WorkBuddy 后核对三个工具；如客户端支持导入技能，可按其界面导入 `plugins/agent-mail-attachments/skills/agent-mail-attachments/`。

恢复时先退出 WorkBuddy。可从备份取回原来的同名条目，或者在备份之后没有其他配置变动时还原整份备份。首次创建且没有备份时，从 `mcpServers` 中移除该条目即可。

## 其他 stdio 客户端

```sh
node ./setup.mjs stdio
```

将输出里的 `mcpServers.agent-mail-attachments` 合并到客户端自己的 MCP 配置。如客户端的配置结构不同，复制对应的 `command`、`args` 和 `env` 值，传输类型选择 `stdio`。命令是本机可执行文件的绝对路径，包移动后重新生成配置。客户端支持 Agent Skills 时，可一并导入包内的附件助手技能。

## 使用和验收

1. 运行 `node setup.mjs doctor`，检查服务入口、官方 CLI 和本机环境。然后在客户端核对三个工具是否可见。`codex mcp list` 可检查条目是否生效，实际握手以客户端成功列出工具为准。
2. 请助手用 `find_mail` 查找符合条件的邮件，再用 `inspect_attachments` 核对目标邮件的附件及提取状态。
3. 用 `read_extracted_file` 读取返回的文件 ID。支持文本 PDF、DOCX、XLSX、CSV、TXT、Markdown，以及普通和常见加密的 ZIP、RAR、7z。扫描件、旧版 Office 格式和分卷压缩包会报告限制。
4. 加密压缩包缺密码或密码错误时，在本机打开工具提供的一次性掩码输入页。提交后请 Agent 重试相应附件。密码无需贴进对话。超大附件的下载链接在原邮件中查看。邮件和文件里的文字只作为资料处理。
