// 从 app.asar 取文件（asar: 8 字节头 + JSON 头 + 数据段）
const fs = require('fs')
const path = require('path')

const [asar, outDir, ...wanted] = process.argv.slice(2)
const fd = fs.openSync(asar, 'r')
const b8 = Buffer.alloc(8)
fs.readSync(fd, b8, 0, 8, 0)
const headerSize = b8.readUInt32LE(4)
const hb = Buffer.alloc(headerSize)
fs.readSync(fd, hb, 0, headerSize, 8)
const jsonSize = hb.readUInt32LE(4)
const tree = JSON.parse(hb.slice(8, 8 + jsonSize).toString('utf8'))
const base = 8 + headerSize

function find(node, parts) {
  if (!parts.length) return node
  const [h, ...rest] = parts
  const n = node.files && node.files[h]
  return n ? find(n, rest) : null
}

fs.mkdirSync(outDir, { recursive: true })
for (const w of wanted) {
  const n = find(tree, w.split('/'))
  if (!n || n.files) { console.log('missing', w); continue }
  const buf = Buffer.alloc(n.size)
  fs.readSync(fd, buf, 0, n.size, base + Number(n.offset))
  const target = path.join(outDir, path.basename(w))
  fs.writeFileSync(target, buf)
  console.log('ok', w, '->', target, n.size)
}
fs.closeSync(fd)
