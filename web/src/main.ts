import './style.css'
import { groups, groupOf, Selection, type Marker } from './events'
import { csv, markers, moneyCsv, clipWindows, stamp } from './exports'
import { showMoney } from './chart'
import type { Balance } from './wallet'
const el = <T extends HTMLElement = HTMLElement>(id: string) => document.getElementById(id) as T
interface Session {
  file: File
  duration: number
  events: Marker[]
  money: Balance[]
  unchecked: Set<Marker>
}
const sessions: Session[] = [],
  filter = new Selection(),
  urls: string[] = []
const fileInput = el<HTMLInputElement>('files'),
  recording = el<HTMLSelectElement>('recording'),
  all = el<HTMLInputElement>('select-all')
let controller: AbortController | null = null
const session = () => sessions[recording.selectedIndex]
const visible = () => session()?.events.filter((e) => filter.includes(e.label)) ?? []
const selected = () => visible().filter((e) => !session().unchecked.has(e))
const stem = (name: string) => name.replace(/\.[^.]+$/, '')
function clearDownloads() {
  el('downloads').replaceChildren()
  for (const url of urls) URL.revokeObjectURL(url)
  urls.length = 0
}
function download(blob: Blob, name: string, keep = false) {
  const a = document.createElement('a'),
    url = URL.createObjectURL(blob)
  a.href = url
  a.download = name
  a.textContent = 'Download ' + name
  if (keep) {
    urls.push(url)
    el('downloads').append(a)
  } else document.body.append(a)
  a.click()
  if (!keep) {
    a.remove()
    window.setTimeout(() => URL.revokeObjectURL(url), 30000)
  }
}
function buttons() {
  const rows = visible(),
    picked = selected().length
  all.disabled = !rows.length || !!controller
  all.checked = !!rows.length && picked === rows.length
  all.indeterminate = picked > 0 && picked < rows.length
  el('selected').textContent = picked + ' selected'
  for (const id of ['csv', 'srt', 'clips'])
    el<HTMLButtonElement>(id).disabled = !picked || !!controller
  el<HTMLButtonElement>('money-csv').disabled = !session()?.money.length || !!controller
}
function eventList() {
  const rows = visible(),
    body = el('rows')
  body.replaceChildren()
  el('count').textContent = rows.length + (rows.length === 1 ? ' event' : ' events')
  el('empty').hidden = !!rows.length
  el('empty').textContent = session()
    ? 'No events match your filters.'
    : 'Your detected events will appear here.'
  function cell(tr: HTMLTableRowElement, s: string) {
    tr.insertCell().textContent = s
  }
  for (const family of groups.keys()) {
    const members = rows.filter((r) => groupOf(r.label) === family)
    if (!members.length) continue
    const header = document.createElement('tr')
    header.className = 'group'
    const td = header.insertCell()
    td.colSpan = 5
    td.textContent = family + ' · ' + members.length
    body.append(header)
    for (const m of members) {
      const tr = document.createElement('tr'),
        box = document.createElement('input')
      box.type = 'checkbox'
      box.checked = !session().unchecked.has(m)
      box.setAttribute('aria-label', 'Select ' + m.label + ' at ' + stamp(m.start))
      box.onchange = () => {
        if (box.checked) session().unchecked.delete(m)
        else session().unchecked.add(m)
        buttons()
      }
      tr.insertCell().append(box)
      for (const value of [stamp(m.start), m.label, m.cash || '—', m.xp || '—']) cell(tr, value)
      body.append(tr)
    }
  }
  buttons()
}
function filters() {
  const root = el('filters')
  root.replaceChildren()
  const presets = document.createElement('div')
  presets.className = 'presets'
  for (const label of ['Kills only', 'All events', 'Clear']) {
    const button = document.createElement('button')
    button.textContent = label
    button.onclick = () => {
      for (const name of groups.keys())
        filter.group(name, label === 'All events' || (label === 'Kills only' && name === 'Kills'))
      filters()
      eventList()
    }
    presets.append(button)
  }
  root.append(presets)
  function check(parent: HTMLElement, name: string, on: boolean, act: (on: boolean) => void) {
    const label = document.createElement('label'),
      box = document.createElement('input')
    box.type = 'checkbox'
    box.checked = on
    box.onchange = () => {
      act(box.checked)
      filters()
      eventList()
    }
    label.append(box, document.createTextNode(' ' + name))
    parent.append(label)
    return box
  }
  for (const [group, known] of groups) {
    const names = [
      ...new Set([
        ...known,
        ...(session()?.events ?? []).map((e) => e.label).filter((s) => groupOf(s) === group),
      ]),
    ]
    const wrap = document.createElement('div')
    wrap.className = 'family'
    root.append(wrap)
    const groupBox = check(wrap, group, filter.groups.has(group), (v) => filter.group(group, v))
    const count = names.filter((s) => filter.includes(s)).length
    if (names.length) {
      groupBox.checked = count === names.length
      groupBox.indeterminate = count > 0 && count < names.length
    }
    const items = document.createElement('div')
    items.className = 'types'
    wrap.append(items)
    for (const name of names) check(items, name, filter.includes(name), (v) => filter.type(name, v))
  }
}
function show() {
  clearDownloads()
  filters()
  eventList()
  showMoney(session()?.money ?? [], session()?.duration ?? 0)
}
function activity(name: string, frac: number) {
  el('status').textContent = name
  el<HTMLProgressElement>('progress').value = Math.min(1, Math.max(0, frac))
}
async function run(work: (signal: AbortSignal) => Promise<void>) {
  if (controller) return
  controller = new AbortController()
  const signal = controller.signal
  el('activity').hidden = false
  fileInput.disabled = true
  recording.disabled = true
  el('messages').textContent = ''
  el<HTMLButtonElement>('cancel').disabled = false
  buttons()
  try {
    await work(signal)
  } catch (error) {
    el('messages').textContent = signal.aborted
      ? 'Cancelled. Completed recordings are still available.'
      : String(error instanceof Error ? error.message : error)
  } finally {
    controller = null
    el('activity').hidden = true
    fileInput.disabled = false
    recording.disabled = !sessions.length
    buttons()
  }
}
async function add(files: File[]) {
  if (!files.length || controller) return
  await run(async (signal) => {
    activity('Opening recording…', 0)
    const { scan } = await import('./scan')
    for (const file of files) {
      signal.throwIfAborted()
      try {
        const result = await scan(file, signal, (t, d, phase) =>
          activity(phase + ' · ' + file.name + ' · ' + stamp(t) + ' / ' + stamp(d), t / d),
        )
        if (!sessions.length) recording.replaceChildren()
        sessions.push({ file, ...result, unchecked: new Set() })
        recording.add(new Option(file.name, String(sessions.length - 1)))
        recording.selectedIndex = sessions.length - 1
        show()
      } catch (e) {
        signal.throwIfAborted()
        el('messages').append(
          document.createTextNode(
            file.name + ' · ' + (e instanceof Error ? e.message : String(e)) + '\n',
          ),
        )
      }
    }
  })
}
fileInput.onchange = () => {
  void add([...(fileInput.files ?? [])])
  fileInput.value = ''
}
const drop = el('drop')
for (const event of ['dragenter', 'dragover'])
  drop.addEventListener(event, (e) => {
    e.preventDefault()
    drop.classList.add('over')
  })
drop.ondragleave = () => drop.classList.remove('over')
drop.ondrop = (e) => {
  e.preventDefault()
  drop.classList.remove('over')
  void add([...(e.dataTransfer?.files ?? [])])
}
el('cancel').onclick = () => {
  controller?.abort()
  el<HTMLButtonElement>('cancel').disabled = true
}
recording.onchange = show
all.onchange = () => {
  for (const e of visible()) {
    if (all.checked) session().unchecked.delete(e)
    else session().unchecked.add(e)
  }
  eventList()
}
el('csv').onclick = () =>
  download(
    new Blob([csv(session().file.name, selected())], { type: 'text/csv;charset=utf-8' }),
    stem(session().file.name) + '.csv',
  )
el('srt').onclick = () =>
  download(
    new Blob([markers(session().file.name, selected(), session().duration)], {
      type: 'application/x-subrip',
    }),
    stem(session().file.name) + '.srt',
  )
el('money-csv').onclick = () =>
  download(
    new Blob([moneyCsv(session().file.name, session().money)], { type: 'text/csv;charset=utf-8' }),
    stem(session().file.name) + '-money.csv',
  )
el('clips').onclick = () => {
  const s = session(),
    cuts = clipWindows(selected(), s.duration)
  void run(async (signal) => {
    clearDownloads()
    activity('Preparing clips…', 0)
    const { clip } = await import('./media')
    for (const [i, cut] of cuts.entries()) {
      const label = 'Exporting clip ' + (i + 1) + ' of ' + cuts.length
      activity(label, i / cuts.length)
      const blob = await clip(s.file, cut.start, cut.end, signal, (n) =>
        activity(label, (i + n) / cuts.length),
      )
      download(
        blob,
        stem(s.file.name) + '-' + stamp(cut.start).replace(/[:.]/g, '-') + '.mp4',
        true,
      )
    }
  })
}
filters()
eventList()
