import glyphData from '../../src/wallet-glyphs.txt?raw'

// Geometry in pixels at 1080p, from the right edge. Both readers use the
// same source templates; a font update only needs to change one data file.
export const hud = {
  reference: 1080,
  width: 420,
  height: 176,
  top: 56,
  zoom: 2,
  firstRow: 13,
  rowSpacing: 20.9,
  walletWidth: 420,
  gameWidth: 190,
}
const rows = 19,
  cols = 8,
  width = hud.gameWidth,
  size = rows * cols
const glyphs = glyphData
  .trim()
  .split(/\r?\n/)
  .map((line) => {
    const [symbol, w, ...pixels] = line.trim().split(/\s+/)
    return {
      symbol,
      width: Number(w),
      ink: Uint8Array.from(pixels.join(''), (c) => parseInt(c, 16)),
    }
  })
export function parseBalance(text: string) {
  const clean = text.trim().replace(/\s/g, '').replace(/[−–]/g, '-')
  if (!/^-?\$(?:0|[1-9]\d{0,2}(?:,\d{3})*)$/.test(clean)) return null
  const n = Number(clean.replace(/[$,]/g, ''))
  return Number.isSafeInteger(n) ? n : null
}
function match(ink: Uint8Array, left: number, w: number, peak: number) {
  const sample = new Uint8Array(size)
  for (let y = 0; y < rows; y++)
    for (let x = 0; x < cols; x++)
      sample[y * cols + x] = Math.min(
        15,
        Math.round(
          (ink[y * width + left + Math.floor(((2 * x + 1) * w) / (2 * cols))] * 15) / peak,
        ),
      )
  const scores = new Map<string, number>()
  for (const glyph of glyphs) {
    const diff = Math.abs(w - glyph.width)
    if (diff > 2) continue
    let score = Math.floor((diff * size) / 3)
    for (let i = 0; i < size; i++) score += Math.abs(sample[i] - glyph.ink[i])
    scores.set(glyph.symbol, Math.min(scores.get(glyph.symbol) ?? Infinity, score))
  }
  const [best, next] = [...scores].sort((a, b) => a[1] - b[1])
  return best && best[1] <= 2.6 * size && (next?.[1] ?? Infinity) - best[1] >= 0.32 * size
    ? best[0]
    : null
}
export function readWallet(gray: Uint8Array, stride = hud.walletWidth): number | null {
  const offset = stride - width,
    ink = new Uint8Array(rows * width),
    columns = new Uint8Array(width),
    histogram = new Uint16Array(256)
  for (let x = 0; x < width - 20; x++) {
    const bg = (gray[23 * stride + offset + x] + gray[46 * stride + offset + x]) >> 1
    for (let y = 0; y < rows; y++) {
      const light = Math.max(0, gray[(26 + y) * stride + offset + x] - bg)
      ink[y * width + x] = light
      columns[x] = Math.max(columns[x], light)
      if (x >= 120 && x < 161) histogram[light]++
    }
  }
  let peak = 255,
    count = histogram[peak]
  while (peak > 0 && count < 45) count += histogram[--peak]
  if (peak < 18) return null
  const threshold = Math.max(12, Math.floor(peak * 0.29))
  let right = width - 26,
    text = ''
  while (right >= width - 34 && columns[right] <= threshold) right--
  if (right < width - 34) return null
  while (right >= 0 && text.length < 20) {
    let left = right
    while (left > 0 && columns[left - 1] > threshold) left--
    const w = right - left + 1
    if (w > 12) return null
    const c = match(ink, left, w, peak)
    if (!c) return null
    text = c + text
    right = left - 1
    while (right >= 0 && columns[right] <= threshold) right--
    if (c === '$') {
      if (right >= 0 && left - right <= 5) {
        let start = right,
          upper = rows,
          lower = -1
        while (start > 0 && columns[start - 1] > threshold) start--
        for (let y = 0; y < rows; y++)
          for (let x = start; x <= right; x++)
            if (ink[y * width + x] > threshold) {
              upper = Math.min(upper, y)
              lower = y
            }
        if (
          right - start >= 2 &&
          right - start <= 10 &&
          upper >= 5 &&
          lower <= 13 &&
          lower - upper <= 3
        )
          text = '-' + text
      }
      return parseBalance(text)
    }
    if (left - right > 10) return null
  }
  return null
}
export function menuWallet(gray: Uint8Array) {
  function border(from: number, to: number) {
    for (let x = from; x >= Math.max(3, to); x--) {
      if (
        [19, 31, 43].every((y) => {
          const i = y * hud.walletWidth + x
          return gray[i] - Math.max(gray[i - 3], gray[i + 3]) >= 17
        })
      )
        return x
    }
    return -1
  }
  const right = border(hud.walletWidth - 45, hud.walletWidth - 54)
  if (right < 0) return null
  const token = border(right - 44, right - 132)
  if (token < 0) return null
  const end = border(token - 5, token - 12)
  if (end < 0) return null
  const left = border(end - 27, Math.max(3, end - 164))
  if (left < 0) return null
  // The lobby inserts a gold counter and a narrow icon between the account
  // balance and the rightmost rank box. The in-match menu has no gold counter.
  if (end - left >= 60 && end - left <= 84) {
    const iconRight = border(left - 4, left - 9)
    const iconLeft = iconRight < 0 ? -1 : border(iconRight - 40, iconRight - 54)
    const balanceRight = iconLeft < 0 ? -1 : border(iconLeft - 4, iconLeft - 8)
    const balanceLeft = balanceRight < 0 ? -1 : border(balanceRight - 82, balanceRight - 120)
    if (balanceLeft >= 3)
      return { x: balanceLeft + 2, width: balanceRight - balanceLeft - 3 }
  }
  return { x: left + 2, width: end - left - 3 }
}
export interface Balance {
  time: number
  lastSeen: number
  balance: number
}
export class MoneyTimeline {
  points: Balance[] = []
  private candidate: number | null = null
  private first = 0
  private last = -Infinity
  private reads = 0
  add(time: number, value: number | null, required = 2) {
    if (value === null) return
    if (value !== this.candidate || time - this.last > 2) {
      this.candidate = value
      this.first = time
      this.reads = 0
    }
    this.last = time
    if (++this.reads < required) return
    const p = this.points.at(-1)
    if (!p || p.balance !== value || this.first - p.lastSeen > 3)
      this.points.push({ time: this.first, lastSeen: time, balance: value })
    else p.lastSeen = time
  }
}
