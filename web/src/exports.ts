import type { Marker } from './events'
import type { Balance } from './wallet'
export function stamp(t: number, srt = false) {
  const ms = Math.round(t * 1000),
    pad = (n: number, w = 2) => String(n).padStart(w, '0')
  return (
    pad(Math.floor(ms / 3600000)) +
    ':' +
    pad(Math.floor(ms / 60000) % 60) +
    ':' +
    pad(Math.floor(ms / 1000) % 60) +
    (srt ? ',' : '.') +
    pad(ms % 1000, 3)
  )
}
const quote = (v: unknown) => '"' + String(v).replace(/"/g, '""') + '"'
const seconds = (n: number) => String(Number(n.toFixed(6)))
export function csv(name: string, events: Marker[]) {
  return (
    '\ufeffrecording,start_seconds,end_seconds,start,end,types,cash,xp,source_text,catalogued,samples,source\r\n' +
    events
      .map(
        (e) =>
          [
            name,
            seconds(e.start),
            seconds(e.end),
            stamp(e.start),
            stamp(e.end),
            e.label,
            e.cash,
            e.xp,
            e.raw,
            e.known ? 'True' : 'False',
            e.samples,
            'HUD',
          ]
            .map(quote)
            .join(',') + '\r\n',
      )
      .join('')
  )
}
export function moneyCsv(name: string, points: Balance[]) {
  return (
    '\ufeffrecording,first_seen_seconds,first_seen,last_seen_seconds,last_seen,balance,change,net_change\r\n' +
    points
      .map(
        (p, i) =>
          [
            quote(name),
            seconds(p.time),
            stamp(p.time),
            seconds(p.lastSeen),
            stamp(p.lastSeen),
            p.balance,
            i ? p.balance - points[i - 1].balance : '',
            p.balance - points[0].balance,
          ].join(',') + '\r\n',
      )
      .join('')
  )
}
export const windowFor = (m: Marker, duration: number) => ({
  start: Math.max(0, m.start - 10),
  end: Math.min(duration, m.end + 5),
})
export function clipWindows(events: Marker[], duration: number) {
  const cuts: { start: number; end: number }[] = []
  for (const e of [...events].sort((a, b) => a.start - b.start)) {
    const cut = windowFor(e, duration),
      last = cuts.at(-1)
    if (last && cut.start <= last.end + 1) last.end = Math.max(last.end, cut.end)
    else cuts.push(cut)
  }
  return cuts
}
export function markers(name: string, events: Marker[], duration: number) {
  return (
    [
      '1\n00:00:00,000 --> ' +
        stamp(Math.min(1, duration), true) +
        '\nSTART OF RECORDING | ' +
        name,
      ...events.map((e, i) => {
        const cut = windowFor(e, duration)
        return (
          i +
          2 +
          '\n' +
          stamp(cut.start, true) +
          ' --> ' +
          stamp(cut.end, true) +
          '\n' +
          e.label +
          ' | Original time ' +
          stamp(e.start)
        )
      }),
    ].join('\n\n') + '\n\n'
  )
}
