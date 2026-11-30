import { spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { constants, promises as fs } from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDeepStrictEqual, TextDecoder } from 'node:util';

const serverName = 'agent-mail-attachments';
const onWindows = process.platform === 'win32';
const executableSuffix = onWindows ? '.exe' : '';
const serverDirectory = fileURLToPath(new URL(`./plugins/${serverName}/server/`, import.meta.url));
const serverPath = path.join(serverDirectory, `${serverName}${executableSuffix}`);
const usage = `用法
  node setup.mjs workbuddy  写入 Windows 用户的 WorkBuddy MCP 配置
  node setup.mjs stdio      输出可合并到客户端配置的 JSON
  node setup.mjs codex      输出可合并到 Codex config.toml 的配置
  node setup.mjs doctor [--online]  检查授权，可选实际连接邮箱

可设置 AGENTLY_CLI_PATH、AGENTLY_WORKSPACE 和 AGENTLY_NODE_PATH。路径须为绝对路径，AGENTLY_WORKSPACE 是授权配置名。`;

function requireAbsolute(label, value) {
  if (!path.isAbsolute(value) || (onWindows && /^[\\/](?![\\/])/.test(value))) {
    throw new Error(`${label} 必须为绝对路径。`);
  }
}

async function checkExecutable(label, value) {
  requireAbsolute(label, value);
  if (onWindows ? !/\.exe$/i.test(value) : /\.(bat|cmd|ps1|js|mjs|cjs|sh)$/i.test(value)) {
    throw new Error(`${label} 必须指向原生可执行文件。`);
  }

  const info = await fs.stat(value).catch((error) => {
    throw new Error(`${label} 无法读取（${error.code}）`);
  });
  if (!info.isFile()) throw new Error(`${label} 必须指向可执行文件。`);
  if (!onWindows) await fs.access(value, constants.X_OK);
}

async function readOverrides() {
  const overrides = {};
  for (const name of ['AGENTLY_CLI_PATH', 'AGENTLY_WORKSPACE', 'AGENTLY_NODE_PATH']) {
    const value = process.env[name];
    if (!value) continue;
    if (name === 'AGENTLY_WORKSPACE') {
      if (!/^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/.test(value)) {
        throw new Error(`${name} 必须是 1 至 64 字符的授权配置名，例如 codex。`);
      }
    } else {
      await checkExecutable(name, value);
    }
    overrides[name] = value;
  }
  return overrides;
}

function isObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

async function readConfigBytes(configPath) {
  try {
    const info = await fs.lstat(configPath);
    if (!info.isFile()) throw new Error(`MCP 配置必须是普通文件：${configPath}`);
    return await fs.readFile(configPath);
  } catch (error) {
    if (error.code === 'ENOENT') return null;
    throw error;
  }
}

function parseConfig(bytes) {
  if (bytes === null) return {};
  let config;
  try {
    config = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
  } catch {
    throw new Error('WorkBuddy 配置不是有效的 UTF-8 JSON。原文件已保留。');
  }
  if (!isObject(config)) throw new Error('WorkBuddy 配置的顶层必须为 JSON 对象。');
  if (Object.hasOwn(config, 'mcpServers') && !isObject(config.mcpServers)) {
    throw new Error('WorkBuddy 配置中的 mcpServers 必须为 JSON 对象。');
  }
  return config;
}

async function installWorkBuddy(entry) {
  const profile = process.env.USERPROFILE || homedir();
  requireAbsolute('用户目录', profile);
  const configDir = path.join(profile, '.workbuddy');
  const configPath = path.join(configDir, 'mcp.json');
  const lockPath = path.join(configDir, `.${serverName}.setup.lock`);
  await fs.mkdir(configDir, { recursive: true, mode: 0o700 });

  const lock = await fs.open(lockPath, 'wx', 0o600).catch((error) => {
    if (error.code === 'EEXIST') {
      throw new Error(`检测到安装锁 ${lockPath}。确认没有安装脚本在运行后，可删除该锁再重试。`);
    }
    throw error;
  });

  try {
    const previous = await readConfigBytes(configPath);
    const config = parseConfig(previous);
    const servers = config.mcpServers ?? {};
    if (isDeepStrictEqual(servers[serverName], entry)) {
      console.log(`配置已是最新：${configPath}`);
      return;
    }

    const updated = { ...config, mcpServers: { ...servers, [serverName]: entry } };
    const transactionId = `${new Date().toISOString().replace(/[:.]/g, '-')}-${randomUUID()}`;
    const tempPath = path.join(configDir, `.${serverName}.${transactionId}.tmp`);
    try {
      await fs.writeFile(tempPath, `${JSON.stringify(updated, null, 2)}\n`, { flag: 'wx', mode: 0o600 });
      const current = await readConfigBytes(configPath);
      if (!(previous === null ? current === null : current?.equals(previous))) {
        throw new Error('配置在安装期间被其他程序修改。请退出 WorkBuddy 后重试。');
      }
      if (previous !== null) {
        const backupPath = `${configPath}.${transactionId}.bak`;
        await fs.writeFile(backupPath, previous, { flag: 'wx', mode: 0o600 });
        console.log(`已备份：${backupPath}`);
      }
      await fs.rename(tempPath, configPath);
      console.log(`已更新：${configPath}`);
    } finally {
      await fs.rm(tempPath, { force: true });
    }
  } finally {
    await lock.close();
    await fs.rm(lockPath, { force: true });
  }
}

function printCodexConfig(entry) {
  const quote = (value) => JSON.stringify(value).replace(/\x7f/g, '\\u007f');
  console.log(`[mcp_servers.${serverName}]`);
  console.log(`command = ${quote(entry.command)}`);
  console.log(`args = [${entry.args.map(quote).join(', ')}]`);
  if (entry.env) {
    const pairs = Object.entries(entry.env).map(([name, value]) => `${name} = ${quote(value)}`);
    console.log(`env = { ${pairs.join(', ')} }`);
  }
}

async function main(args) {
  const [action] = args;
  if (args.length === 0 || (args.length === 1 && ['--help', '-h'].includes(action))) {
    console.log(usage);
    return;
  }
  const online = action === 'doctor' && args.length === 2 && args[1] === '--online';
  if ((!online && args.length !== 1) || !['workbuddy', 'stdio', 'codex', 'doctor'].includes(action)) {
    throw new Error(usage);
  }
  if (action === 'workbuddy' && !onWindows) {
    throw new Error('WorkBuddy 自动写入使用 Windows 用户配置路径。可用 stdio 生成通用配置。');
  }

  await checkExecutable('server 中的附件助手', serverPath);
  const overrides = await readOverrides();
  if (action === 'doctor') {
    const result = spawnSync(serverPath, online ? ['doctor', '--online'] : ['doctor'], {
      cwd: serverDirectory,
      env: { ...process.env, ...overrides },
      stdio: 'inherit',
      windowsHide: true,
    });
    if (result.error) throw result.error;
    if (result.signal) throw new Error(`doctor 被中断（${result.signal}）。`);
    process.exitCode = result.status ?? 1;
    return;
  }

  const entry = { command: serverPath, args: ['serve'] };
  if (Object.keys(overrides).length > 0) entry.env = overrides;
  if (action === 'workbuddy') {
    await installWorkBuddy(entry);
  } else if (action === 'codex') {
    printCodexConfig(entry);
  } else {
    console.log(JSON.stringify({ mcpServers: { [serverName]: entry } }, null, 2));
  }
}

main(process.argv.slice(2)).catch((error) => {
  console.error(error.message);
  process.exitCode = 1;
});
