import { describe, expect, it } from 'vitest'
import { EventTracker, groupOf, groups, parseEvent, Selection, type Marker } from '../src/events'
import { MoneyTimeline, menuWallet, readWallet, parseBalance, hud } from '../src/wallet'
import templates from '../../src/wallet-glyphs.txt?raw'
import { csv, markers, clipWindows, moneyCsv, stamp } from '../src/exports'
import { changed, hasText, rewardStrip } from '../src/pixels'

it('skips flat rewards and keeps the coordinates of a lower text row in the OCR crop', async () => {
  const width = 840,
    height = 352
  const gray = new Uint8Array(width * height).fill(32)
  const out = new Uint8Array(width * height)
  expect(rewardStrip(gray, width, out)).toBeNull()
  const center = Math.round((hud.firstRow + 2 * hud.rowSpacing) * hud.zoom)
  for (let y = center - 7; y <= center + 7; y++) {
    for (let x = 674; x < 730; x += 8) gray.fill(230, y * width + x, y * width + x + 3)
  }
  const strip = rewardStrip(gray, width, out)!
  const header = `P5\n${width} ${center + 20}\n255\n`
  expect(await strip.slice(0, header.length).text()).toBe(header)
  expect(strip.size).toBe(header.length + width * (center + 20))
  expect(out[center * width + 674]).toBe(0)
  // Payouts flash as dark digits on a white box while the label stays light.
  for (let y = center - 13; y <= center + 13; y++) gray.fill(250, y * width + 738, y * width + 764)
  gray[center * width + 746] = 25
  expect(rewardStrip(gray, width, out)).not.toBeNull()
  expect(out[center * width + 744]).toBe(255)
  expect(out[center * width + 746]).toBe(0)
})

it('skips unchanged crops and detects a small change confined to one HUD row', () => {
  const before = new Uint8Array(240 * 60).fill(40),
    after = before.slice()
  expect(changed(before, undefined, 240)).toBe(true)
  expect(changed(after, before, 240)).toBe(false)
  after.fill(220, 240 * 24 + 144, 240 * 24 + 156)
  expect(changed(after, before, 240)).toBe(true)
  expect(hasText(before, 240, 60)).toBe(false)
})

describe('reward feed', () => {
  it('parses every shared catalogue entry with spaced cash', () => {
    for (const labels of groups.values())
      for (const label of labels) {
        expect(parseEvent(label + ' +$1, 500')).toMatchObject({
          label,
          reward: '$1,500',
          known: true,
        })
      }
    expect(parseEvent('HEADSH0T KILL +225 XP')?.label).toBe('HEADSHOT KILL')
    expect(parseEvent('SHUTDOWN KILL +$S8,250')).toMatchObject({
      label: 'SHUTDOWN KILL',
      reward: '$8,250',
    })
    expect(parseEvent('HEADSHOT KILL +§7,000')?.reward).toBe('$7,000')
    expect(parseEvent('KILL ASSIST | +328 |', 26, true)?.reward).toBe('$328')
    expect(parseEvent('KILL ASSIST +8328', 26, true)?.reward).not.toBe('$8328')
    expect(parseEvent('KILL ASSIST +328', 26)?.reward).not.toBe('$328')
    expect(parseEvent('HEADSHOT KILL +$2;600')).toMatchObject({
      label: 'HEADSHOT KILL',
      reward: '',
    })
    expect(parseEvent('FIELD TEST AWARD 250 XP')).toMatchObject({ reward: '250XP', known: false })
    expect(parseEvent('random scenery')).toBeNull()
  })
  it('defaults to kills and supports per-group overrides', () => {
    const s = new Selection()
    expect(s.includes('KILL')).toBe(true)
    expect(s.includes('KILL ASSIST')).toBe(false)
    expect(s.includes('Double Kill')).toBe(true)
    expect(groupOf('Killed by')).toBe('Combat')
    s.type('KILL ASSIST', true)
    expect(s.includes('KILL ASSIST')).toBe(true)
    s.group(groupOf('KILL ASSIST'), false)
    expect(s.includes('KILL ASSIST')).toBe(false)
    s.group('Other', true)
    expect(s.includes('NEW AWARD')).toBe(true)
  })
  it('tracks concurrent rows, payout changes and gaps', () => {
    const t = new EventTracker(hud.rowSpacing * hud.zoom)
    for (let i = 0; i < 3; i++)
      t.add(i / 3, [parseEvent('KILL 250XP', 20)!, parseEvent('KILL 200XP', 64)!])
    for (let i = 3; i < 5; i++) t.add(i / 3, [parseEvent('KILL +$1,500', 20)!])
    t.add(6, [parseEvent('KILL +$300', 20)!])
    const result = t.finish()
    expect(result.map((r) => [r.start, r.samples, r.xp, r.cash])).toEqual([
      [0, 3, '250XP', ''],
      [0, 3, '200XP', ''],
      [1, 2, '', '$1,500'],
      [6, 1, '', '$300'],
    ])
  })
  it('reconnects the XP phase of a kill after missed samples', () => {
    for (const gap of [2, 8 / 3, 11 / 3]) {
      const t = new EventTracker(hud.rowSpacing * hud.zoom)
      t.add(0, [parseEvent('KILL +$2,500', 24)!])
      t.add(1 / 3, [parseEvent('KILL', 24)!])
      for (let i = 2; i / 3 < gap + 1 / 3; i++) t.add(i / 3, [])
      t.add(gap + 1 / 3, [parseEvent('KILL 250XP', 26)!])
      expect(t.finish()).toMatchObject([{ label: 'KILL', cash: '$2,500', xp: '250XP', samples: 3 }])
    }
  })
  it('tracks the recorded kill as it scrolls up a row during a dropout', () => {
    const t = new EventTracker(hud.rowSpacing * hud.zoom)
    t.add(5307 + 1 / 6, [{ ...parseEvent('KILL +2/500', 194)!, flash: true }])
    t.add(5309.5, [parseEvent('KILL', 192.5)!])
    t.add(5313 + 1 / 6, [parseEvent('KILL 250XP', 152)!])
    expect(t.finish()).toMatchObject([{ label: 'KILL', samples: 3, xp: '250XP' }])
  })
  it('keeps a new payout flash and a concurrent kill in another row separate', () => {
    const t = new EventTracker(hud.rowSpacing * hud.zoom)
    t.add(0, [parseEvent('KILL 250XP', 26)!])
    t.add(1 / 3, [parseEvent('KILL 250XP', 26)!])
    t.add(2, [{ ...parseEvent('KILL +$2,500', 26)!, flash: true }])
    t.add(7 / 3, [parseEvent('KILL +$2,500', 26)!, parseEvent('KILL 250XP', 65)!])
    expect(t.finish().map((m) => [m.start, m.samples])).toEqual([
      [0, 2],
      [2, 2],
      [7 / 3, 1],
    ])
  })
  it('joins the cash and XP phases of the kill seen through trees in the Steam reel', () => {
    const t = new EventTracker(hud.rowSpacing * hud.zoom)
    t.add(57 + 1 / 6, [parseEvent('KILL +$2.000-', 26)!])
    t.add(62.5, [parseEvent('KILL 275XP.', 26)!])
    t.add(63, [{ ...parseEvent('KILL +$2,000', 26)!, flash: true }])
    expect(t.finish().map((m) => [m.start, m.end, m.cash, m.xp])).toEqual([
      [57 + 1 / 6, 62.5, '$2,000', '275XP'],
      [63, 63, '$2,000', ''],
    ])
  })
  it('rejoins an already-read XP notification after it moves up a row', () => {
    const t = new EventTracker(hud.rowSpacing * hud.zoom)
    t.add(11 + 1 / 6, [parseEvent('HEADSHOT KILL +$4,500', 68)!])
    t.add(14.5, [parseEvent('HEADSHOT KILL 303XP', 68)!])
    t.add(17 + 5 / 6, [parseEvent('HEADSHOT KILL 303XP', 26)!])
    expect(t.finish()).toMatchObject([{ label: 'HEADSHOT KILL', cash: '$4,500', xp: '303XP', samples: 3 }])
  })
  it('reconnects the XP after a menu masks the feed without changing video times', () => {
    const t = new EventTracker(hud.rowSpacing * hud.zoom)
    t.add(81 + 5 / 6, [parseEvent('KILL +$2,250', 68)!])
    t.add(84.5, [parseEvent('KILL', 68)!])
    for (let i = 255; i < 278; i++) t.add(i / 3, [], true)
    t.add(92 + 5 / 6, [parseEvent('KILL 275XP', 68)!])
    expect(t.finish()).toMatchObject([{ start: 81 + 5 / 6, end: 92 + 5 / 6, cash: '$2,250', xp: '275XP' }])
  })
  it('votes through a single misread XP digit while keeping a distinct assist', () => {
    const t = new EventTracker(hud.rowSpacing * hud.zoom)
    for (const [i, xp] of [50, 50, 25, 25, 25, 26, 26, 25, 25].entries())
      t.add(i / 3, [parseEvent(`REVIVED PLAYER ASSIST ${xp}XP`, 26)!])
    expect(t.finish().map((m) => [m.xp, m.samples])).toEqual([['50XP', 2], ['25XP', 7]])
  })
})

describe('wallet', () => {
  // Render the original stroke templates back into a normalized 1080p HUD.
  function draw(value: string, wideEight = false) {
    const gray = new Uint8Array(hud.walletWidth * 56).fill(24),
      offset = hud.walletWidth - hud.gameWidth
    let right = hud.gameWidth - 30
    for (const ch of [...value].reverse()) {
      const fields = templates
        .split(/\r?\n/)
        .find((l) => l.startsWith(ch === '8' && wideEight ? '8 9 ' : ch + ' '))!
        .split(' ')
      const w = Number(fields[1]),
        ink = fields.slice(2).join(''),
        left = right - w + 1
      for (let y = 0; y < 19; y++)
        for (let x = 0; x < w; x++)
          gray[(26 + y) * hud.walletWidth + offset + left + x] =
            24 + 14 * parseInt(ink[y * 8 + Math.floor(((x + 0.5) * 8) / w)], 16)
      right = left - 3
    }
    return gray
  }
  it('matches actual glyph shapes, including zero and comma groups', () => {
    expect(readWallet(draw('$0'))).toBe(0)
    expect(readWallet(draw('$325,843'))).toBe(325843)
    expect(readWallet(draw('$355,846', true))).toBe(355846)
    expect(readWallet(new Uint8Array(hud.walletWidth * hud.top))).toBeNull()
    expect(parseBalance('−$1,234')).toBe(-1234)
    expect(parseBalance('$12,34')).toBeNull()
  })
  it('isolates wallet from the menu token box', () => {
    const gray = new Uint8Array(hud.walletWidth * hud.top)
    for (const x of [180, 280, 289, 371])
      for (let y = 14; y < 49; y++) gray[y * hud.walletWidth + x] = 185
    expect(menuWallet(gray)).toEqual({ x: 182, width: 97 })
  })
  it('finds the account balance to the left of the lobby gold counter', () => {
    for (const [start, end, iconLeft, iconRight, goldLeft] of [[58, 157, 163, 209, 214], [60, 153, 158, 205, 210]]) {
      const gray = new Uint8Array(hud.walletWidth * hud.top)
      for (const x of [start, end, iconLeft, iconRight, goldLeft, 284, 289, 371])
        for (let y = 14; y < 49; y++) gray[y * hud.walletWidth + x] = 185
      expect(menuWallet(gray)).toEqual({ x: start + 2, width: end - start - 3 })
    }
  })
  it('confirms repeated values, ignores noise and preserves chart gaps', () => {
    const m = new MoneyTimeline()
    for (const [t, n] of [
      [0, 500],
      [0.3, 500],
      [0.6, 9],
      [1, 500],
      [1.3, 500],
      [7, 500],
      [7.3, 500],
      [8, 0],
      [8.3, 0],
    ])
      m.add(t, n)
    expect(m.points).toEqual([
      { time: 0, balance: 500, lastSeen: 1.3 },
      { time: 7, balance: 500, lastSeen: 7.3 },
      { time: 8, balance: 0, lastSeen: 8.3 },
    ])
    expect(moneyCsv('A', m.points)).toContain('00:00:08.300,0,-500,-500')
  })
})
describe('editor exports', () => {
  const marker: Marker = {
    start: 8,
    end: 10,
    label: 'KILL',
    raw: 'KILL +$300',
    cash: '$300',
    xp: '',
    known: true,
    samples: 4,
  }
  it('quotes filenames and carries the same CSV fields', () => {
    expect(csv('a,"b".mov', [marker])).toContain(
      '"a,""b"".mov","8","10","00:00:08.000","00:00:10.000","KILL","$300","","KILL +$300","True","4","HUD"',
    )
  })
  it('bounds marker times, merges nearby clips and keeps separate windows', () => {
    expect(stamp(3599.9998)).toBe('01:00:00.000')
    expect(markers('x', [marker], 13)).toContain(
      '00:00:00,000 --> 00:00:13,000\nKILL | Original time 00:00:08.000',
    )
    expect(
      clipWindows(
        [marker, { ...marker, start: 25, end: 26 }, { ...marker, start: 43, end: 45 }],
        48,
      ),
    ).toEqual([
      { start: 0, end: 31 },
      { start: 33, end: 48 },
    ])
  })
})
