import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { scan } from '../src/scan'

// Exercise the real scheduler and scan loop with controllable video and OCR latency.
const state = vi.hoisted(() => ({
  index: 0,
  closed: 0,
  height: 1080,
  transfer: 'bt709',
  walletCopies: 0,
  cropFramesClosed: 0,
  sourceDraws: 0,
  failFeed: false,
  walletOcrDraws: [] as boolean[],
  workers: 0,
  terminated: 0,
  calls: [] as string[],
  release: () => {},
  gate: Promise.resolve(),
  disposed: false,
}))
vi.mock('../src/media', () => ({
  openVideo: () => ({
    getPrimaryVideoTrack: () => ({
      getCodec: () => 'avc',
      getDecoderConfig: () => null,
      canDecode: () => true,
      getFirstTimestamp: () => 0,
      getDurationFromMetadata: () => 12,
    }),
    dispose: () => {
      state.disposed = true
    },
  }),
}))
vi.mock('mediabunny', () => ({
  VideoSampleSink: class {
    async *samplesAtTimestamps(times: Iterable<number>) {
      for (const _ of times) {
        if (state.disposed) return
        state.index++
        yield {
          displayWidth: 1920,
          displayHeight: state.height,
          visibleRect: { width: 1920, height: state.height },
          colorSpace: { transfer: state.transfer, matrix: 'bt709', primaries: 'bt709' },
          draw() { state.sourceDraws++ },
          close() {
            state.closed++
          },
        }
      }
    }
  },
}))
vi.mock('../src/pixels', () => ({
  surface: (width: number, height: number, willReadFrequently = true) => ({
    canvas: { width, height, willReadFrequently },
    ctx: {
      clearRect() {},
      getImageData() { return { data: new Uint8ClampedArray(0) } },
      putImageData() { state.walletCopies++ },
      drawImage(source: { willReadFrequently: boolean }) {
        if (width === 380) state.walletOcrDraws.push(source.willReadFrequently)
        else if (state.failFeed) throw Error('Failed to draw event feed')
      },
    },
    gray: () => Uint8Array.of(state.index),
  }),
  changed: () => true,
  hasText: () => true,
  payoutFlash: () => false,
  rewardStrip: (gray: Uint8Array) => new Blob([String(gray[0])]),
  walletImage: () => new Blob(['wallet']),
}))
vi.mock('../src/wallet', async (original) => ({
  ...(await original<typeof import('../src/wallet')>()),
  menuWallet: () => null,
  readWallet: (gray: Uint8Array) => (gray[0] <= 12 ? 500 : gray[0] <= 24 ? 700 : null),
}))
vi.mock('tesseract.js', async (original) => ({
  ...(await original<typeof import('tesseract.js')>()),
  createWorker: async () => ({
    id: 'worker-' + ++state.workers,
    terminate: () => {
      state.terminated++
    },
    recognize: async (image: Blob, options: { tessedit_pageseg_mode: string }) => {
      state.calls.push(options.tessedit_pageseg_mode)
      await state.gate
      const value = await image.text()
      // The first reading completes after later ones on other workers.
      if (value === '1') await new Promise((resolve) => setTimeout(resolve, 10))
      const text =
        value === 'wallet' ? '$900' : Number(value) <= 6 ? 'KILL 250XP' : 'KILL ASSIST 200XP'
      const word = { text, bbox: { x0: 100, x1: value === 'wallet' ? 320 : 750, y0: 18, y1: 36 } }
      return { data: { text, blocks: [{ paragraphs: [{ lines: [{ words: [word] }] }] }] } }
    },
  }),
}))

beforeEach(() => {
  Object.assign(state, {
    index: 0,
    closed: 0,
    height: 1080,
    transfer: 'bt709',
    walletCopies: 0,
    cropFramesClosed: 0,
    sourceDraws: 0,
    failFeed: false,
    walletOcrDraws: [],
    workers: 0,
    terminated: 0,
    calls: [],
    disposed: false,
  })
  state.gate = new Promise<void>((resolve) => {
    state.release = resolve
  })
  vi.stubGlobal('location', new URL('https://example.test'))
  vi.stubGlobal('navigator', { hardwareConcurrency: 8 })
  vi.stubGlobal('VideoDecoder', class {})
  vi.stubGlobal('VideoFrame', class { close() { state.cropFramesClosed++ } })
  vi.stubGlobal('OffscreenCanvas', class {})
  vi.stubGlobal('isSecureContext', true)
})
afterEach(() => {
  state.release()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

it('bounds queued crops, skips OCR for confident balance changes, and replays readings in video order', async () => {
  const log = vi.spyOn(console, 'info').mockImplementation(() => {})
  const result = scan(new File([], 'test.mp4'), new AbortController().signal, () => {})
  await vi.waitFor(() => expect(state.closed).toBe(20))
  expect(state.index).toBe(state.closed)
  expect(state.calls).toHaveLength(4)
  state.release()
  const { money, events } = await result
  expect(state.terminated).toBe(4)
  expect(state.walletCopies).toBe(state.closed)
  expect(state.cropFramesClosed).toBe(state.closed)
  expect(state.sourceDraws).toBe(state.closed)
  expect(state.walletOcrDraws).toEqual(Array(12).fill(true))
  expect(money.map((p) => p.balance)).toEqual([500, 700, 900])
  expect(events.map((e) => [e.label, e.samples])).toEqual([
    ['KILL', 6],
    ['KILL ASSIST', 30],
  ])
  expect(log).toHaveBeenCalledWith('Wardogs Markers scan timing', {
    totalMs: expect.any(Number),
    decodeMs: expect.any(Number),
    eventOcrMs: expect.any(Number),
    walletOcrMs: expect.any(Number),
    eventOcrCalls: 36,
    walletOcrCalls: 12,
  })
})

it.each([[1440, 'bt709'], [1080, 'pq']] as const)(
  'keeps the %ip %s wallet on the software canvas',
  async (height, transfer) => {
    state.height = height
    state.transfer = transfer
    state.release()
    await scan(new File([], 'test.mp4'), new AbortController().signal, () => {})
    expect(state.walletCopies).toBe(0)
    expect(state.cropFramesClosed).toBe(0)
    expect(state.sourceDraws).toBe(2 * state.closed)
    expect(state.walletOcrDraws).toEqual(Array(12).fill(true))
  },
)

it('closes both the crop and decoded sample if drawing the event feed fails', async () => {
  state.failFeed = true
  await expect(scan(new File([], 'test.mp4'), new AbortController().signal, () => {}))
    .rejects.toThrow('Failed to draw event feed')
  expect(state.cropFramesClosed).toBe(1)
  expect(state.closed).toBe(1)
  expect(state.disposed).toBe(true)
})

it.each([
  [2, 2],
  [undefined, 3],
])(
  'cancels a full queue with %s hardware threads and releases all %i workers',
  async (threads, workers) => {
    vi.stubGlobal('navigator', { hardwareConcurrency: threads })
    const controller = new AbortController()
    const result = scan(new File([], 'test.mp4'), controller.signal, () => {})
    await vi.waitFor(() => expect(state.closed).toBe(20))
    controller.abort()
    await expect(result).rejects.toMatchObject({ name: 'AbortError' })
    expect(state.disposed).toBe(true)
    expect(state.index).toBe(state.closed)
    expect(state.workers).toBe(workers)
    expect(state.terminated).toBe(workers)
  },
)
