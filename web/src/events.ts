import catalogue from '../../src/events.txt?raw'

export const groups = new Map<string, string[]>()
const family = new Map<string, string>()
let section = 'Other'
for (const line of catalogue
  .split(/\r?\n/)
  .map((s) => s.trim())
  .filter(Boolean)) {
  if (line.startsWith('[')) {
    section = line.slice(1, -1)
    groups.set(section, [])
  } else {
    groups.get(section)!.push(line)
    family.set(line, section)
  }
}
// Steam names are filter aliases, not English reward-feed OCR candidates.
const aliases = new Map([
  ['KILLED', 'Kills'],
  ['DOUBLE KILL', 'Kills'],
  ['KILLED BY', 'Combat'],
  ['REVIVED', 'Medical'],
])
export const groupOf = (label: string) =>
  family.get(label.toUpperCase()) ?? aliases.get(label.toUpperCase()) ?? 'Other'
export class Selection {
  groups = new Set(['Kills'])
  exceptions = new Map<string, boolean>()
  includes(label: string) {
    return this.exceptions.get(label.toUpperCase()) ?? this.groups.has(groupOf(label))
  }
  group(name: string, selected: boolean) {
    for (const key of this.exceptions.keys()) if (groupOf(key) === name) this.exceptions.delete(key)
    if (selected) this.groups.add(name)
    else this.groups.delete(name)
  }
  type(label: string, selected: boolean) {
    label = label.toUpperCase()
    if (this.groups.has(groupOf(label)) === selected) this.exceptions.delete(label)
    else this.exceptions.set(label, selected)
  }
}

export interface Reading {
  label: string
  raw: string
  reward: string
  y: number
  known: boolean
  exact: boolean
  flash?: boolean
}
export interface Marker {
  start: number
  end: number
  label: string
  raw: string
  cash: string
  xp: string
  known: boolean
  samples: number
}
const key = (s: string) => s.toUpperCase().replace(/[^A-Z0-9]/g, '')
const lookup = new Map([...family.keys()].map((s) => [key(s), s]))
function distance(a: string, b: string) {
  const row = Array.from({ length: b.length + 1 }, (_, i) => i)
  for (let i = 1; i <= a.length; i++) {
    let diagonal = row[0]
    row[0] = i
    for (let j = 1; j <= b.length; j++) {
      const old = row[j]
      row[j] = Math.min(old + 1, row[j - 1] + 1, diagonal + Number(a[i - 1] !== b[j - 1]))
      diagonal = old
    }
  }
  return row[b.length]
}
export function parseEvent(raw: string, y = 0, flash = false): Reading | null {
  // A flashing currency sign can be read twice or as a section sign.
  let line = raw.replace(/[$§][S§$]+(?=\s*\d)|§(?=\s*\d)/g, '$')
  // The white cash box can hide the currency sign. Require the visible plus
  // and the game's thousands grouping before restoring it.
  if (flash) line = line.replace(/\+\s*(\d{1,3}(?:,\d{3})*)(?=\s*\|?\s*$)/, '+$$$1')
  const match =
    /(?:[+−–-]?\s*\$\s*\d+(?:\s*[,.]\s*\d+)*(?![\d,.])|[+−–-]?\s*\d[\d,.]*\s*X\s*P)\b/i.exec(line)
  let text = (match ? line.slice(0, match.index) : line)
    .trim()
    .replace(/^[|^+•▲\s-]+|[|^+•▲\s-]+$/g, '')
  const suffix = /\s+(?=[^A-Za-z]*[\d$]|[+*•.][S$]|[S$]\d)\S*(?:\s+\S{1,4}){0,2}$/i.exec(text)
  if (suffix && lookup.has(key(text.slice(0, suffix.index)))) text = text.slice(0, suffix.index)
  if (/^TIP /i.test(text) && match) text = 'TIP'
  const k = key(text)
  if (k.length < 3 || k.length > 60) return null
  let label = lookup.get(k)
  if (!label && k.length >= 8) {
    const suffixes = [...lookup.keys()].filter((s) => s.endsWith(k))
    if (suffixes.length) {
      if (suffixes.length !== 1 || suffixes[0].length - k.length > 5) return null
      label = lookup.get(suffixes[0])
    }
  }
  if (!label) {
    const limit = Math.min(3, Math.floor(k.length / 6))
    let min = limit + 1
    for (const [candidate, name] of lookup) {
      if (Math.abs(candidate.length - k.length) > limit) continue
      const d = distance(candidate, k)
      if (d < min) {
        min = d
        label = name
      } else if (d === min) label = undefined
    }
  }
  if (!label && !(match && /^[A-Z][A-Z '\-]{2,45}$/.test(text))) return null
  let reward = (match?.[0] ?? '')
    .replace(/\s/g, '')
    .replace(/[−–]/g, '-')
    .replace(/^\+/, '')
    .toUpperCase()
  // A malformed thousands separator must not turn "$2;600" into a $2 marker.
  if (
    reward.includes('$') &&
    match &&
    /^\s*[:;]\s*\d/.test(line.slice(match.index + match[0].length))
  )
    reward = ''
  if (reward.includes('$'))
    reward = /^-?\$\d+(?:[.,]\d{3})*(?:\.\d{2})?$/.test(reward)
      ? reward.replace(/\.(?=\d{3}\b)/g, ',')
      : ''
  return {
    label: label ?? text,
    raw,
    reward,
    y,
    known: !!label,
    exact: !!label && key(label) === k,
  }
}

type Track = {
  marker: Marker
  votes: Map<string, number>
  y: number
  exact: boolean
  flash: number
  lastVisible: number
  pending?: { time: number; visible: number; read: Reading }
}
function track(t: number, r: Reading): Track {
  return {
    marker: {
      start: t,
      end: t,
      label: r.label,
      raw: r.raw,
      known: r.known,
      samples: 0,
      cash: '',
      xp: '',
    },
    votes: new Map(),
    y: r.y,
    exact: r.exact,
    flash: -Infinity,
    lastVisible: -Infinity,
  }
}
function observe(a: Track, t: number, visible: number, r: Reading) {
  const m = a.marker
  m.end = t
  m.samples++
  a.y = r.y
  a.lastVisible = visible
  if (r.flash) a.flash = t
  if (!r.reward) return
  const count = (a.votes.get(r.reward) ?? 0) + 1
  a.votes.set(r.reward, count)
  const field = r.reward.includes('$') ? 'cash' : 'xp'
  if (count > (a.votes.get(m[field]) ?? 0)) m[field] = r.reward
}
export class EventTracker {
  private tracks: Track[] = []
  private active: Track[] = []
  private hidden = 0
  private previousTime = 0
  constructor(private rowStep: number) {}
  add(t: number, rows: Reading[], menu = false) {
    // The reward feed can resume the same animation when the menu closes.
    // Keep its visible time separate from the timestamps exported to editors.
    if (menu && rows.length === 0) this.hidden += t - this.previousTime
    this.previousTime = t
    const visible = t - this.hidden
    this.active = this.active.filter(
      (a) => visible - (a.pending?.visible ?? a.lastVisible) <= 6 && t - (a.pending?.time ?? a.marker.end) <= 20,
    )
    const available = new Set(this.active)
    for (const r of rows) {
      const rank = (a: Track) =>
        Math.abs(a.y - r.y) -
        (r.reward && [a.marker.cash, a.marker.xp].includes(r.reward) ? 1000 : 0)
      let a = [...available]
        .filter((a) => {
          if (a.marker.label !== r.label) return false
          const gap = t - (a.pending?.time ?? a.marker.end)
          if (gap <= 2.5) return true
          // A notification can move up as an older row expires. On busy
          // backgrounds, the only legible reads can be the initial cash and final XP.
          const rise = a.y - r.y
          const cashToXp = !a.marker.xp && (a.marker.cash !== '' || Number.isFinite(a.flash))
          const sameXp = a.marker.xp === r.reward
          const visibleGap = visible - (a.pending?.visible ?? a.lastVisible)
          const verified = (sameXp || a.marker.cash !== '') && a.marker.known && r.exact
          return (
            !r.flash &&
            r.reward.endsWith('XP') &&
            (Math.abs(rise) < 14 || ((cashToXp || sameXp) && Math.abs(rise - this.rowStep) < 14)) &&
            (!a.marker.xp || sameXp) &&
            (gap <= 4 || (verified && (visibleGap <= 4 || cashToXp)))
          )
        })
        .sort((a, b) => rank(a) - rank(b))[0]
      if (a) available.delete(a)
      const fresh =
        a &&
        r.flash &&
        ((a.marker.xp && r.reward.includes('$') && t - a.marker.end > 0.5) ||
          (t - a.marker.start > 3.5 && t - a.flash > 2))
      const xp = a?.marker.xp
      // A single mistaken digit on a continuously visible XP row should vote
      // on the amount instead of opening another notification.
      const digitNoise =
        a && xp && r.reward.endsWith('XP') && xp.length === r.reward.length &&
        t - a.marker.end <= 1 && Math.abs(a.y - r.y) < 14 && distance(xp, r.reward) === 1
      const changed = a && r.reward && a.marker.samples >= 2 && xp && r.reward !== xp && !digitNoise
      if (a && !fresh && changed && !a.pending) {
        a.pending = { time: t, visible, read: r }
        continue
      }
      const pending = a?.pending
      if (a) a.pending = undefined
      const split = pending && !digitNoise && pending.read.reward === r.reward
      if (!a || fresh || split) {
        if (a) this.active = this.active.filter((old) => old !== a)
        if (pending && !split) observe(a, pending.time, pending.visible, pending.read)
        a = track(split ? pending.time : t, split ? pending.read : r)
        this.tracks.push(a)
        this.active.push(a)
      }
      if (pending && (!fresh || split)) observe(a, pending.time, pending.visible, pending.read)
      observe(a, t, visible, r)
    }
  }
  finish(): Marker[] {
    for (const a of this.tracks)
      if (a.pending) {
        observe(a, a.pending.time, a.pending.visible, a.pending.read)
        a.pending = undefined
      }
    const tracks = this.tracks.sort((a, b) => a.marker.start - b.marker.start)
    let neighbors: Track[] = [],
      next = 0
    return tracks
      .filter(({ marker, exact, y }) => {
        // Only simultaneous rewards can be fragments of the same HUD row.
        neighbors = neighbors.filter((other) => other.marker.end >= marker.start - 2.5)
        while (next < tracks.length && tracks[next].marker.start <= marker.start + 2.5)
          neighbors.push(tracks[next++])
        if (
          marker.samples < 2 &&
          !(marker.known && (marker.cash || marker.xp || (exact && marker.label.length > 4)))
        )
          return false
        return !neighbors.some(({ marker: other, y: otherY }) => {
          if (other === marker || !other.known || Math.abs(otherY - y) >= 14) return false
          if (!marker.known && key(other.label).endsWith(key(marker.label))) return true
          return (
            other.samples > marker.samples &&
            other.start <= marker.start + 0.5 &&
            other.end >= marker.end - 0.5 &&
            other.label.endsWith(' ' + marker.label)
          )
        })
      })
      .map((a) => a.marker)
  }
}
