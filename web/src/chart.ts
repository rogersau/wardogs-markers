import type { Balance } from './wallet'
import { stamp } from './exports'
const cash = new Intl.NumberFormat('en-US', {
  style: 'currency',
  currency: 'USD',
  maximumFractionDigits: 0,
})
export function showMoney(points: Balance[], duration: number) {
  const canvas = document.querySelector<HTMLCanvasElement>('#chart')!,
    slider = document.querySelector<HTMLInputElement>('#point')!
  const summary = document.querySelector('#money-summary')!,
    scrubber = document.querySelector<HTMLElement>('#scrubber')!
  resize?.disconnect()
  canvas.onclick = null
  slider.oninput = null
  canvas.hidden = scrubber.hidden = !points.length
  if (!points.length) {
    summary.textContent = 'No confirmed wallet balance.'
    return
  }
  const first = points[0].balance,
    last = points.at(-1)!.balance
  summary.textContent =
    'Opening ' +
    cash.format(first) +
    '   ·   Closing ' +
    cash.format(last) +
    '   ·   Net ' +
    (last > first ? '+' : '') +
    cash.format(last - first)
  let lo = first,
    hi = first
  for (const p of points) {
    lo = Math.min(lo, p.balance)
    hi = Math.max(hi, p.balance)
  }
  slider.max = String(points.length - 1)
  slider.value = '0'
  const draw = () => {
    const w = canvas.clientWidth,
      h = 155,
      dpr = devicePixelRatio || 1
    canvas.width = w * dpr
    canvas.height = h * dpr
    const ctx = canvas.getContext('2d')!
    ctx.scale(dpr, dpr)
    const x = (t: number) => 78 + (t / duration) * (w - 90),
      y = (n: number) => (hi === lo ? 67 : 123 - ((n - lo) / (hi - lo)) * 109)
    ctx.fillStyle = '#bccac5'
    ctx.font = '12px system-ui'
    for (const v of new Set([lo, hi])) {
      ctx.fillText(cash.format(v), 2, y(v) + 4)
      ctx.strokeStyle = '#354144'
      ctx.beginPath()
      ctx.moveTo(77, y(v))
      ctx.lineTo(w - 10, y(v))
      ctx.stroke()
    }
    ctx.fillText('0:00', 78, 148)
    ctx.fillText(stamp(duration).slice(0, 8), w - 62, 148)
    ctx.strokeStyle = '#cef88c'
    ctx.lineWidth = 2
    ctx.beginPath()
    for (let i = 0; i < points.length; i++) {
      const p = points[i],
        prev = points[i - 1]
      if (prev && p.time - prev.lastSeen <= 3) {
        ctx.lineTo(x(p.time), y(prev.balance))
        ctx.lineTo(x(p.time), y(p.balance))
      } else ctx.moveTo(x(p.time), y(p.balance))
      ctx.lineTo(Math.max(x(p.time) + 1, x(p.lastSeen)), y(p.balance))
    }
    ctx.stroke()
    const point = points[Number(slider.value)]
    ctx.fillStyle = '#fff'
    ctx.beginPath()
    ctx.arc(x(point.time), y(point.balance), 4, 0, Math.PI * 2)
    ctx.fill()
    document.querySelector('#point-label')!.textContent =
      stamp(point.time) + ' to ' + stamp(point.lastSeen) + '   ·   ' + cash.format(point.balance)
  }
  canvas.onclick = (e) => {
    const t = ((e.offsetX - 78) / (canvas.clientWidth - 90)) * duration
    let min = Infinity
    points.forEach((p, i) => {
      const d = Math.max(0, p.time - t, t - p.lastSeen)
      if (d < min) {
        min = d
        slider.value = String(i)
      }
    })
    draw()
  }
  slider.oninput = draw
  resize = new ResizeObserver(draw)
  resize.observe(canvas)
  draw()
}
let resize: ResizeObserver | undefined
