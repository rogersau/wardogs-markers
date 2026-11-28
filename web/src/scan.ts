import { VideoSampleSink } from 'mediabunny'
import { simd } from 'wasm-feature-detect'
import { createWorker, OEM, PSM, type Worker, type Word } from 'tesseract.js'
import { openVideo } from './media'
import { EventTracker, parseEvent, type Reading } from './events'
import { hud, menuWallet, readWallet, parseBalance, MoneyTimeline } from './wallet'

import { surface, changed, hasText, rewardStrip, payoutFlash, walletImage } from './pixels'

function eventRows(words: Word[], gray: Uint8Array, w: number, h: number) {
  const center = (word: Word) => (word.bbox.y0 + word.bbox.y1) / 2
  const lines: Word[][] = []
  for (const word of words.sort((a, b) => center(a) - center(b))) {
    const height = word.bbox.y1 - word.bbox.y0
    if (height < 9 || height > 41) continue
    let row = lines.at(-1)
    if (!row || center(word) - center(row[0]) > 12) lines.push((row = []))
    row.push(word)
  }
  const readings: Reading[] = []
  for (const row of lines) {
    row.sort((a, b) => a.bbox.x0 - b.bbox.x0)
    if (row.at(-1)!.bbox.x1 < w - 220) continue
    let start = 0
    for (let j = 1; j < row.length; j++) if (row[j].bbox.x0 - row[j - 1].bbox.x1 > 55) start = j
    const y = center(row[start])
    const flash = payoutFlash(gray, w, h, y)
    const r = parseEvent(
      row
        .slice(start)
        .map((word) => word.text)
        .join(' '),
      y,
      flash,
    )
    if (r) {
      r.flash = flash
      readings.push(r)
    }
  }
  return readings
}
async function abortable<T>(promise: Promise<T>, signal: AbortSignal) {
  signal.throwIfAborted()
  let cancel!: () => void
  try {
    return await Promise.race([
      promise,
      new Promise<never>((_, reject) => {
        cancel = () => reject(signal.reason)
        signal.addEventListener('abort', cancel, { once: true })
      }),
    ])
  } finally {
    signal.removeEventListener('abort', cancel)
  }
}
export type Progress = (time: number, duration: number, phase: string) => void
export async function scan(file: File, signal: AbortSignal, progress: Progress) {
  if (
    !globalThis.isSecureContext ||
    !('VideoDecoder' in globalThis) ||
    !('OffscreenCanvas' in globalThis)
  )
    throw Error(
      'Scanning needs WebCodecs and OffscreenCanvas. Open this site in a recent Chrome or Edge browser over HTTPS.',
    )
  const input = openVideo(file)
  let worker: Worker | undefined
  const cancel = () => input.dispose()
  signal.addEventListener('abort', cancel, { once: true })
  try {
    signal.throwIfAborted()
    const track = await input.getPrimaryVideoTrack()
    if (!track)
      throw Error(
        'This file has no readable video track. Choose an MP4, MKV, MOV or WebM recording.',
      )
    const codec = await track.getCodec()
    if (!(await track.canDecode()))
      throw Error(
        'This browser cannot decode ' +
          (codec === 'hevc' ? 'HEVC (H.265)' : (codec ?? 'this video codec')) +
          '. Use a compatible browser, the Windows app, or an H.264 recording.',
      )
    const origin = await track.getFirstTimestamp()
    const duration =
      ((await track.getDurationFromMetadata()) ?? (await track.computeDuration())) - origin
    if (!Number.isFinite(duration) || duration <= 0)
      throw Error('The recording has no usable duration.')
    const feed = surface(hud.width * hud.zoom, hud.height * hud.zoom),
      wallet = surface(hud.walletWidth, hud.top),
      digits = surface(380, 68)
    const events = new EventTracker(),
      money = new MoneyTimeline()
    const contrast = new Uint8Array(feed.canvas.width * feed.canvas.height)
    let previousFeed: Uint8Array | undefined,
      lastRows: Reading[] = []
    let previousDigits: Uint8Array | undefined,
      previousAmount: number | null = null,
      previousBox = ''
    const base = new URL(import.meta.env.BASE_URL + 'ocr/', location.origin).href
    let segmentation: PSM | undefined
    const recognize = async (image: Blob, mode: PSM) => {
      if (!worker) {
        progress(current, duration, 'Loading English OCR')
        // Model loading errors can arrive through errorHandler before createWorker resolves.
        let failed!: (reason: unknown) => void
        const startupError = new Promise<never>((_, reject) => {
          failed = reject
        })
        const opening = createWorker('eng', OEM.LSTM_ONLY, {
          workerPath: base + 'worker.min.js',
          corePath: base + ((await simd()) ? 'core-simd.wasm.js' : 'core.wasm.js'),
          langPath: base,
          workerBlobURL: false,
          errorHandler: failed,
        })
        void opening.then(
          (w) => {
            if (signal.aborted) void w.terminate()
          },
          () => {},
        )
        worker = await abortable(Promise.race([opening, startupError]), signal)
      }
      if (segmentation !== mode) {
        await abortable(worker.setParameters({ tessedit_pageseg_mode: mode }), signal)
        segmentation = mode
      }
      signal.throwIfAborted()
      const { data } = await abortable(worker.recognize(image, {}, { blocks: true }), signal)
      return data
    }
    // Sample the middle of each third of a second, including a short final interval.
    const sampleTime = (index: number) => (index / 3 + Math.min((index + 1) / 3, duration)) / 2
    function* times() {
      for (let i = 0; i / 3 < duration; i++) yield origin + sampleTime(i)
    }
    let frame = 0,
      current = 0,
      decoded = false
    for await (const sample of new VideoSampleSink(track).samplesAtTimestamps(times())) {
      current = sampleTime(frame++)
      if (!sample) continue
      decoded = true
      try {
        signal.throwIfAborted()
        const w = sample.displayWidth,
          h = sample.displayHeight
        const scale = h / hud.reference,
          fw = Math.min(w, hud.width * scale),
          ww = Math.min(w, hud.walletWidth * scale)
        sample.draw(
          feed.ctx,
          w - fw,
          hud.top * scale,
          fw,
          hud.height * scale,
          0,
          0,
          feed.canvas.width,
          feed.canvas.height,
        )
        sample.draw(wallet.ctx, w - ww, 0, ww, hud.top * scale, 0, 0, hud.walletWidth, hud.top)
      } finally {
        sample.close()
      }
      progress(current, duration, 'Scanning')
      const gray = feed.gray(),
        w = feed.canvas.width,
        h = feed.canvas.height
      if (changed(gray, previousFeed, w)) {
        previousFeed = gray
        lastRows = []
        const strip = rewardStrip(gray, w, contrast)
        if (strip) {
          const data = await recognize(strip, PSM.SPARSE_TEXT)
          const words = (data.blocks ?? []).flatMap((b) =>
            b.paragraphs.flatMap((p) => p.lines.flatMap((l) => l.words)),
          )
          lastRows = eventRows(words, gray, w, h)
        }
      }
      events.add(current, lastRows)
      const strip = wallet.gray(),
        menu = menuWallet(strip),
        shape = menu ? null : readWallet(strip)
      let amount = shape
      if (shape === null || shape !== money.points.at(-1)?.balance) {
        const x = menu?.x ?? hud.walletWidth - hud.gameWidth,
          width = menu?.width ?? hud.gameWidth
        // Exclude the left-hand life total. Require the last amount to end
        // inside the same right-edge window used by the Windows reader.
        const box = x + ',' + width
        digits.ctx.clearRect(0, 0, 380, 68)
        digits.ctx.drawImage(wallet.canvas, x, 18, width, 34, 0, 0, width * 2, 68)
        const mask = digits.gray()
        if (box !== previousBox || changed(mask, previousDigits, 380)) {
          previousDigits = mask
          previousBox = box
          previousAmount = null
          if (hasText(mask, 380, 68, 4, 3)) {
            const data = await recognize(walletImage(digits.ctx), PSM.SINGLE_LINE)
            const words = (data.blocks ?? []).flatMap((b) =>
              b.paragraphs.flatMap((p) => p.lines.flatMap((l) => l.words)),
            )
            const right = words.at(-1)?.bbox.x1 ?? 0,
              inset = width * 2 - right
            const match = data.text.replace(/\s/g, '').match(/[-−–]?\$[\d,]+$/)
            if (match && inset >= (menu ? 4 : 46) && inset <= (menu ? 28 : 72))
              previousAmount = parseBalance(match[0])
          }
        }
        amount = previousAmount ?? shape
      }
      money.add(current, amount, shape !== null && amount === shape ? 2 : 3)
    }
    signal.throwIfAborted()
    if (!decoded) throw Error('No video samples could be decoded.')
    return { events: events.finish(), money: money.points, duration }
  } finally {
    signal.removeEventListener('abort', cancel)
    input.dispose()
    if (worker) await worker.terminate()
  }
}
