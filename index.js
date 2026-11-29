// 大肥鱼也要看 · DSH 插件
//
// 把「看手机 / 听手机 / 给手机发话」变成 AI 可直接调用的工具。
// 运行时（dfy.exe / HearWhisper.exe / 语音模型）只需在这台机器上存在一份：
//   - 默认放在 %LOCALAPPDATA%\DaFeiYu
//   - 没有的话，第一次调用会从 GitHub Release 自动下载并解压，用户不用敲任何命令
//
// 可选配置：home（安装目录）、repo（仓库）、releaseUrl（自定义下载地址）

import { execFile } from 'node:child_process'
import { cpSync, createReadStream, createWriteStream, existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs'
import http from 'node:http'
import https from 'node:https'
import os from 'node:os'
import path from 'node:path'

export const inject = ['tools']

const DEFAULT_REPO = 'CrownYou/dsh-whale-sense'

// 下载源：Gitee 优先（国内快），GitHub 兜底
const SOURCES = [
  {
    name: 'github',
    api: (repo) => `https://api.github.com/repos/${repo}/releases/latest`,
  },
  {
    name: 'gitee',
    api: (repo) => `https://gitee.com/api/v5/repos/${repo}/releases/latest`,
  },
]

const OUT = {
  type: 'object',
  additionalProperties: false,
  properties: {
    ok: { type: 'boolean', description: '这次调用是否成功' },
    text: { type: 'string', description: '给人看的结果摘要（含下一步要读的文件路径）' },
  },
}

function homeOf(config) {
  const custom = config && typeof config.home === 'string' ? config.home.trim() : ''
  return custom || path.join(process.env.LOCALAPPDATA || os.homedir(), 'DaFeiYu')
}

function repoOf(config) {
  return (config && typeof config.repo === 'string' && config.repo.trim()) || DEFAULT_REPO
}

function run(exe, args, cwd, timeoutMs) {
  return new Promise((resolve) => {
    execFile(exe, args, { cwd, timeout: timeoutMs, windowsHide: true, maxBuffer: 8 * 1024 * 1024 },
      (error, stdout, stderr) => {
        const text = `${stdout || ''}${stderr || ''}`.trim()
        resolve({ code: error ? (typeof error.code === 'number' ? error.code : 1) : 0, text })
      })
  })
}

function tailLines(text, max = 12) {
  return text.split(/\r?\n/).filter((line) => line.trim() !== '').slice(-max).join('\n')
}

function getJson(url) {
  return new Promise((resolve) => {
    const req = https.get(url, { headers: { 'user-agent': 'dafeiyu-dsh-plugin', accept: 'application/vnd.github+json' } }, (res) => {
      if (res.statusCode !== 200) { res.resume(); return resolve(null) }
      let body = ''
      res.setEncoding('utf8')
      res.on('data', (chunk) => { body += chunk })
      res.on('end', () => { try { resolve(JSON.parse(body)) } catch { resolve(null) } })
    })
    req.on('error', () => resolve(null))
    req.setTimeout(30000, () => { req.destroy(); resolve(null) })
  })
}

/** 从某次 release 的 assets 里挑出「电脑端」的包；支持 PC.zip 或分段 PC.zip.001/.002… */
function pickAssets(assets) {
  const list = (assets || []).filter((a) => {
    const n = a && typeof a.name === 'string' ? a.name : ''
    return n && a.browser_download_url && !/\.tar\.gz$/i.test(n) && !/^v?\d.*\.zip$/i.test(n)
  })
  const isPc = (n) => /电脑端|(^|[^a-z])pc([^a-z]|$)/i.test(n)
  const pc = list.filter((a) => isPc(a.name))
  if (pc.length === 0) return null

  const parts = pc.filter((a) => /\.\d{3}$/.test(a.name))
  if (parts.length > 0) {
    const sorted = parts.sort((a, b) => a.name.localeCompare(b.name))
    return sorted.map((a) => a.browser_download_url)
  }
  const single = pc.find((a) => /\.zip$/i.test(a.name))
  return single ? [single.browser_download_url] : null
}

/** 依次尝试 Gitee、GitHub，返回要下载的 URL 列表（分段时会有多个）。 */
async function resolveAssetUrls(config) {
  const custom = config && typeof config.releaseUrl === 'string' ? config.releaseUrl.trim() : ''
  if (custom) return [custom]

  const repo = repoOf(config)
  const preferred = (config && typeof config.source === 'string' && config.source.trim()) || ''
  const sources = preferred
    ? SOURCES.filter((s) => s.name === preferred).concat(SOURCES.filter((s) => s.name !== preferred))
    : SOURCES

  for (const source of sources) {
    const data = await getJson(source.api(repo))
    const urls = pickAssets(data && data.assets)
    if (urls && urls.length) {
      ctxLog(`大肥鱼：从 ${source.name} 找到安装包（${urls.length} 个文件）`)
      return urls
    }
  }
  throw new Error(`Release 里没找到 PC.zip（或 PC.zip.001 这类分段包）`)
}

let logFn = null
function ctxLog(message) {
  logFn?.(message)
}

function download(url, dest, { deadline, onProgress, redirects = 0 } = {}) {
  return new Promise((resolve, reject) => {
    if (redirects > 5) return reject(new Error('重定向过多'))
    const client = url.startsWith('http://') ? http : https
    const req = client.get(url, { headers: { 'user-agent': 'dafeiyu-dsh-plugin' } }, (res) => {
      if (res.statusCode && res.statusCode >= 300 && res.statusCode < 400 && res.headers.location) {
        res.resume()
        return resolve(download(new URL(res.headers.location, url).toString(), dest, redirects + 1))
      }
      if (res.statusCode !== 200) {
        res.resume()
        return reject(new Error(`HTTP ${res.statusCode}：${url}`))
      }
      const total = Number(res.headers['content-length'] || 0)
      let received = 0
      let lastLog = 0
      const file = createWriteStream(dest)
      res.on('data', (chunk) => {
        received += chunk.length
        if (deadline && Date.now() > deadline) {
          req.destroy(new Error('下载时间超过上限'))
          return
        }
        if (onProgress && Date.now() - lastLog > 5000) {
          lastLog = Date.now()
          onProgress(received, total)
        }
      })
      res.pipe(file)
      file.on('finish', () => file.close(() => resolve(dest)))
      file.on('error', reject)
    })
    req.on('error', reject)
    req.setTimeout(60000, () => req.destroy(new Error('下载无数据超时')))
  })
}

function concatFiles(inputs, dest) {
  return new Promise((resolve, reject) => {
    const out = createWriteStream(dest)
    out.on('error', reject)
    let index = 0
    const next = () => {
      if (index >= inputs.length) {
        out.end(() => resolve(dest))
        return
      }
      const input = createReadStream(inputs[index++])
      input.on('error', reject)
      input.on('end', next)
      input.pipe(out, { end: false })
    }
    next()
  })
}

function withTimeout(promise, ms, message) {
  let timer
  return Promise.race([
    promise,
    new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(message)), ms) }),
  ]).finally(() => clearTimeout(timer))
}

function extractZip(zip, dest) {
  const systemRoot = process.env.SystemRoot || 'C:\\Windows'
  const tar = path.join(systemRoot, 'System32', 'tar.exe')
  if (existsSync(tar)) {
    // Windows 10 1803+ 自带 bsdtar，直接支持 zip，而且快
    return run(tar, ['-xf', zip, '-C', dest], os.tmpdir(), 8 * 60 * 1000)
  }
  const ps = path.join(systemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
  return run(ps,
    ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command',
      `Expand-Archive -LiteralPath '${zip}' -DestinationPath '${dest}' -Force`],
    os.tmpdir(), 8 * 60 * 1000)
}

function findDfyExe(dir) {
  let entries
  try {
    entries = readdirSync(dir, { withFileTypes: true })
  } catch {
    return null
  }
  for (const entry of entries) {
    const full = path.join(dir, entry.name)
    if (entry.isDirectory()) {
      const hit = findDfyExe(full)
      if (hit) return hit
    } else if (entry.name.toLowerCase() === 'dfy.exe' && path.basename(path.dirname(full)).toLowerCase() === 'dfy') {
      return full
    }
  }
  return null
}

export function apply(ctx, config) {
  const home = homeOf(config)
  const dfy = path.join(home, 'dfy', 'dfy.exe')
  const hear = path.join(home, 'HearWhisper.exe')
  const shots = path.join(home, 'shots')

  let installing = null

  /** 运行时缺失时自动下载并解压；返回 null 表示可用，否则返回错误文字。 */
  const missingHint = () =>
    `运行时还没装：先调用 dafeiyu_install（会下载约 325MB 并解压），` +
    `或把 Release 里的 PC.zip 解压到 ${home}。`

  const ensureRuntime = (autoDownload = true) => {
    if (existsSync(dfy)) return Promise.resolve(null)
    if (!autoDownload) return Promise.resolve(missingHint())
    if (installing) return installing

    installing = (async () => {
      const zip = path.join(os.tmpdir(), `dafeiyu-runtime-${Date.now()}.zip`)
      try {
        logFn = (message) => ctx.logger?.info?.(message)
        const urls = await resolveAssetUrls(config)
        const deadline = Date.now() + 15 * 60 * 1000
        const pieces = []
        for (let i = 0; i < urls.length; i += 1) {
          const piece = `${zip}.${String(i + 1).padStart(3, '0')}`
          const label = urls.length > 1 ? `（第 ${i + 1}/${urls.length} 段）` : ''
          ctx.logger?.info?.(`大肥鱼：开始下载${label} ${urls[i]}`)
          await download(urls[i], piece, {
            deadline,
            onProgress: (got, total) => ctx.logger?.info?.(
              `大肥鱼：已下载 ${(got / 1048576).toFixed(0)}MB` + (total ? ` / ${(total / 1048576).toFixed(0)}MB` : '')),
          })
          pieces.push(piece)
        }
        if (pieces.length > 1) {
          ctx.logger?.info?.('大肥鱼：拼接分段文件…')
          await concatFiles(pieces, zip)
          for (const piece of pieces) rmSync(piece, { force: true })
        } else {
          cpSync(pieces[0], zip, { force: true })
          rmSync(pieces[0], { force: true })
        }

        const extract = mkdtempSync(path.join(os.tmpdir(), 'dafeiyu-extract-'))
        const r = await withTimeout(extractZip(zip, extract), 8 * 60 * 1000, '解压超过 8 分钟')
        if (r.code !== 0) throw new Error((r.text || '解压失败') + `（exit ${r.code}）`)

        const found = findDfyExe(extract)
        if (!found) throw new Error('压缩包里没找到 dfy\\dfy.exe')
        const srcRoot = path.dirname(path.dirname(found))
        mkdirSync(home, { recursive: true })
        cpSync(srcRoot, home, { recursive: true, force: true })

        writeFileSync(path.join(home, 'dafeiyu.cmd'),
          '@echo off\r\nset PYTHONIOENCODING=utf-8\r\n"%~dp0dfy\\dfy.exe" %*\r\n', 'ascii')
        writeFileSync(path.join(home, 'dafeiyu-hear.cmd'),
          '@echo off\r\nset PYTHONIOENCODING=utf-8\r\n"%~dp0HearWhisper.exe" %*\r\n', 'ascii')

        rmSync(extract, { recursive: true, force: true })
        ctx.logger?.info?.(`大肥鱼：运行时已安装到 ${home}`)
        return null
      } catch (error) {
        const message = error instanceof Error ? error.message : String(error)
        ctx.logger?.warn?.(`大肥鱼：自动安装运行时失败 ${message}`)
        return `运行时还没装，自动下载失败：${message}\n` +
          `手动方案：下载仓库 Release 里的 PC.zip 解压到 ${home}（或在插件配置里把 home 指向已有目录）。`
      } finally {
        rmSync(zip, { force: true })
        installing = null
      }
    })()

    return installing
  }

  ctx.tools.register(({
    name: 'dafeiyu_install',
    description: '准备大肥鱼运行时：没装就从 GitHub Release 下载电脑端安装包（约 325MB，分段包会自动拼接）并解压到本机，装过就直接返回。下载有 15 分钟上限，超时会报错而不是一直卡住。其他 dafeiyu_* 工具不会自动下载，缺运行时会提示先调用本工具。',
    parameters: {},
    output: { schema: OUT, render: (_a, v) => [{ type: 'text', text: v.text }] },
    timeoutMs: 20 * 60 * 1000,
    isConcurrencySafe: () => false,
    async execute() {
      if (existsSync(dfy)) return { ok: true, text: `运行时已就绪：${home}` }
      const error = await ensureRuntime()
      if (error) return { ok: false, text: error }
      return { ok: true, text: `运行时已安装：${home}` }
    },
    presentCall: () => ({ card: 'generic', title: '准备大肥鱼运行时', kind: 'write' }),
  }))

  ctx.tools.register(({
    name: 'dafeiyu_see',
    description: '看手机摄像头现在的画面：抓一张 JPEG 存到本机并返回路径和帧数，之后用读图工具打开这个路径。手机 App 必须已经点过「启动」，且和电脑同一局域网。',
    parameters: {
      seconds: { type: 'number', description: '抓多久，默认 6 秒；画面静止 4~6 秒够用。' },
    },
    output: { schema: OUT, render: (_a, v) => [{ type: 'text', text: v.text }] },
    timeoutMs: 20 * 60 * 1000,
    isConcurrencySafe: () => false,
    async execute(args) {
      const error = await ensureRuntime(false)
      if (error) return { ok: false, text: error }

      const seconds = Math.min(Math.max(Number(args?.seconds) || 6, 2), 30)
      const r = await run(dfy, ['view', '--ip', 'auto', '--no-gui', '--no-audio', '--seconds', String(seconds)], home, (seconds + 60) * 1000)
      const jpg = path.join(shots, 'latest.jpg')
      const fresh = existsSync(jpg) && Date.now() - statSync(jpg).mtimeMs < 60000
      const summary = r.text.split(/\r?\n/).filter((l) => l.includes('视频：') || l.includes('开始接收')).join('\n')
      if (!fresh) {
        return { ok: false, text: `没拿到新画面。\n${summary || tailLines(r.text)}\n${r.code !== 0 ? '（手机可能没点「启动」，或不在同一 WiFi）' : ''}` }
      }
      return { ok: true, text: `画面已保存：${jpg}\n${summary}` }
    },
    presentCall: () => ({ card: 'generic', title: '看手机画面', kind: 'read' }),
  }))

  ctx.tools.register(({
    name: 'dafeiyu_listen',
    description: '听手机麦克风并把这段说话转成文字（本地 Whisper，离线可用）。返回识别出的句子。',
    parameters: {
      seconds: { type: 'number', description: '听多久，默认 20 秒。' },
    },
    output: { schema: OUT, render: (_a, v) => [{ type: 'text', text: v.text }] },
    timeoutMs: 20 * 60 * 1000,
    isConcurrencySafe: () => false,
    async execute(args) {
      const error = await ensureRuntime(false)
      if (error) return { ok: false, text: error }

      const seconds = Math.min(Math.max(Number(args?.seconds) || 20, 5), 120)
      const r = await run(hear, ['--ip', 'auto', '--model', 'base', '--seconds', String(seconds)], home, (seconds + 180) * 1000)
      const lines = r.text.split(/\r?\n/).filter((l) => l.includes('你（'))
      if (lines.length === 0) return { ok: false, text: `这段没听到可识别的话。\n${tailLines(r.text, 6)}` }
      return { ok: true, text: lines.join('\n') }
    },
    presentCall: () => ({ card: 'generic', title: '听手机说话', kind: 'read' }),
  }))

  ctx.tools.register(({
    name: 'dafeiyu_say',
    description: '让手机出声：推送一句文字到手机（弹横幅，可让手机朗读）。手机端会回复执，确认真的收到了。',
    parameters: {
      text: { type: 'string', description: '要说的话，建议不超过 100 字。' },
      speak: { type: 'boolean', description: '让手机朗读出来，默认 true；false 只弹横幅。' },
    },
    output: { schema: OUT, render: (_a, v) => [{ type: 'text', text: v.text }] },
    timeoutMs: 20 * 60 * 1000,
    isConcurrencySafe: () => true,
    async execute(args) {
      const error = await ensureRuntime(false)
      if (error) return { ok: false, text: error }

      const text = String(args?.text || '').trim()
      if (!text) return { ok: false, text: 'text 不能为空' }
      const argv = ['talk', '--ip', 'auto', '--no-gui', '--send-text', text, '--ttl', '20', '--verify', '--seconds', '2']
      if (args?.speak === false) argv.push('--no-speak')
      const r = await run(dfy, argv, home, 80000)
      const ok = /校验通过/.test(r.text)
      return { ok, text: ok ? `已发送给手机：${text}` : `没确认送达。\n${tailLines(r.text, 6)}` }
    },
    presentCall: () => ({ card: 'generic', title: '让手机说话', kind: 'write' }),
  }))

  ctx.tools.register(({
    name: 'dafeiyu_status',
    description: '查手机在不在线、分辨率、帧率、信号等状态（手机状态回执）。',
    parameters: {},
    output: { schema: OUT, render: (_a, v) => [{ type: 'text', text: v.text }] },
    timeoutMs: 20 * 60 * 1000,
    isConcurrencySafe: () => false,
    async execute() {
      const error = await ensureRuntime(false)
      if (error) return { ok: false, text: error }

      const r = await run(dfy, ['view', '--ip', 'auto', '--no-gui', '--no-audio', '--seconds', '2'], home, 45000)
      const line = r.text.split(/\r?\n/).find((l) => l.includes('手机：{'))
      if (!line) return { ok: false, text: `没收到手机状态。\n${tailLines(r.text, 5)}` }
      return { ok: true, text: line.replace(/^.*手机：/, '手机状态：') }
    },
    presentCall: () => ({ card: 'generic', title: '查手机状态', kind: 'read' }),
  }))
}
