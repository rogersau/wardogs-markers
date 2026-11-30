import { hudSamples, sampleTime } from './samples'
import type { VideoSample } from 'mediabunny'
import { simd } from 'wasm-feature-detect'
import { createScheduler, createWorker, OEM, PSM, type Page, type Word } from 'tesseract.js'
import { openVideo } from './media'
import { EventTracker, parseEvent, type Reading } from './events'
import { hud, menuWallet, readWallet, parseBalance, MoneyTimeline } from './wallet'

import { surface, changed, hasText, rewardStrip, payoutFlash, walletImage } from './pixels'

function words(page: Page) {
  return (page.blocks ?? []).flatMap((b) =>
    b.paragraphs.flatMap((p) => p.lines.flatMap((l) => l.words)),
  )
}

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
  const started = performance.now()
  const timing = {
    totalMs: 0,
    decodeMs: 0,
    eventOcrMs: 0,
    walletOcrMs: 0,
    eventOcrCalls: 0,
    walletOcrCalls: 0,
  }
  const input = openVideo(file)
  const scheduler = createScheduler()
  const stop = new AbortController()
  const running = stop.signal
  const cancel = () => stop.abort(signal.reason)
  running.addEventListener('abort', () => input.dispose(), { once: true })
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
    // Keep neighbouring pixels for bilinear enlargement at the crop boundary.
    const nativeWidth = Math.max(hud.width, hud.walletWidth) + 2
    const nativeHeight = hud.top + hud.height + 2
    let nativeHud: ReturnType<typeof surface> | undefined
    function readNative(sample: VideoSample) {
      const w = sample.displayWidth,
        h = sample.displayHeight
      if (
        h !== hud.reference ||
        w < nativeWidth ||
        h < nativeHeight ||
        sample.visibleRect.width !== w ||
        sample.visibleRect.height !== h ||
        sample.colorSpace.transfer !== 'bt709' ||
        sample.colorSpace.matrix !== 'bt709' ||
        sample.colorSpace.primaries !== 'bt709'
      )
        return null
      nativeHud ??= surface(nativeWidth, nativeHeight, false)
      sample.draw(
        nativeHud.ctx,
        w - nativeWidth,
        0,
        nativeWidth,
        nativeHeight,
        0,
        0,
        nativeWidth,
        nativeHeight,
      )
      return nativeHud.ctx.getImageData(0, 0, nativeWidth, nativeHeight)
    }
    function drawNative(image: ImageData) {
      // The video scaler and the wallet's software canvas scaler round differently.
      const crop = new VideoFrame(image.data, {
        format: 'RGBA',
        codedWidth: nativeWidth,
        codedHeight: nativeHeight,
        timestamp: 0,
      })
      try {
        feed.ctx.drawImage(
          crop,
          nativeWidth - hud.width,
          hud.top,
          hud.width,
          hud.height,
          0,
          0,
          feed.canvas.width,
          feed.canvas.height,
        )
      } finally {
        crop.close()
      }
      const left = nativeWidth - hud.walletWidth
      wallet.ctx.putImageData(image, -left, 0, left, 0, hud.walletWidth, hud.top)
    }
    const events = new EventTracker(hud.rowSpacing * hud.zoom),
      money = new MoneyTimeline()
    const contrast = new Uint8Array(feed.canvas.width * feed.canvas.height)
    // Only small, parsed results survive the queue. Unchanged samples share a reading.
    type Feed = { rows: Reading[] }
    type Wallet = { amount: number | null; required: number }
    const frames: { time: number; feed: Feed; wallet: Wallet; menu: boolean }[] = []
    let previousFeed: Uint8Array | undefined,
      feedRead: Feed = { rows: [] }
    let previousDigits: Uint8Array | undefined,
      previousBox = ''
    let walletRead: Wallet = { amount: null, required: 3 }
    const base = new URL(import.meta.env.BASE_URL + 'ocr/', location.origin).href
    async function startPool() {
      progress(current, duration, 'Loading English OCR')
      const corePath = base + ((await simd()) ? 'core-simd.wasm.js' : 'core.wasm.js')
      running.throwIfAborted()
      async function addWorker() {
        const worker = await createWorker('eng', OEM.LSTM_ONLY, {
          workerPath: base + 'worker.min.js',
          corePath,
          langPath: base,
          workerBlobURL: false,
          errorHandler: (error) => stop.abort(error),
        })
        if (running.aborted) return worker.terminate()
        // Measure service time on the assigned worker, excluding time waiting in the queue.
        scheduler.addWorker({
          ...worker,
          async recognize(...args) {
            const start = performance.now()
            const opts = args[1]
            const wallet =
              opts &&
              'tessedit_pageseg_mode' in opts &&
              opts.tessedit_pageseg_mode === PSM.SINGLE_LINE
            try {
              return await worker.recognize(...args)
            } finally {
              timing[wallet ? 'walletOcrMs' : 'eventOcrMs'] += performance.now() - start
            }
          },
        })
      }
      const count = Math.min(4, Math.max(2, (navigator.hardwareConcurrency || 4) - 1))
      await Promise.all(Array.from({ length: count }, addWorker))
    }
    let ready: Promise<void> | undefined
    const pending = new Set<Promise<void>>()
    function queue(image: Blob, mode: PSM, save: (page: Page) => void) {
      // Tesseract applies recognize options to this job and restores them afterward.
      const options = { tessedit_pageseg_mode: mode, rotateAuto: false }
      timing[mode === PSM.SINGLE_LINE ? 'walletOcrCalls' : 'eventOcrCalls']++
      ready ??= startPool()
      const job = ready
        .then(() => {
          running.throwIfAborted()
          return scheduler.addJob('recognize', image, options, { blocks: true })
        })
        .then(({ data }) => save(data))
        .catch((error) => stop.abort(error))
        .finally(() => pending.delete(job))
      pending.add(job)
    }
    // Sample the middle of each third of a second, including a short final interval.
    let frame = 0,
      current = 0,
      decoded = false
    let decodeStarted = performance.now()
    for await (const sample of hudSamples(
      track,
      origin,
      duration,
      running,
      hud.reference,
      readNative,
    )) {
      current = sampleTime(frame++, duration)
      if (!sample) continue
      decoded = true
      if ('pixels' in sample) {
        running.throwIfAborted()
        drawNative(sample.pixels)
      } else {
        try {
          running.throwIfAborted()
          const native = readNative(sample)
          if (native) drawNative(native)
          else {
            const w = sample.displayWidth,
              scale = sample.displayHeight / hud.reference
            const fw = Math.min(w, hud.width * scale),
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
          }
        } finally {
          sample.close()
        }
      }
      progress(current, duration, 'Scanning')
      const gray = feed.gray(),
        w = feed.canvas.width,
        h = feed.canvas.height
      if (changed(gray, previousFeed, w)) {
        previousFeed = gray
        const result: Feed = { rows: [] }
        feedRead = result
        const strip = rewardStrip(gray, w, contrast)
        if (strip) {
          queue(strip, PSM.SPARSE_TEXT, (page) => {
            result.rows = eventRows(words(page), gray, w, h)
          })
        }
      }
      const strip = wallet.gray(),
        menu = menuWallet(strip),
        shape = menu ? null : readWallet(strip)
      if (shape !== null) {
        walletRead = { amount: shape, required: 2 }
        previousDigits = undefined
      } else {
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
          const result: Wallet = { amount: null, required: 3 }
          walletRead = result
          if (hasText(mask, 380, 68, 4, 3)) {
            queue(walletImage(digits.ctx), PSM.SINGLE_LINE, (page) => {
              const right = words(page).at(-1)?.bbox.x1 ?? 0
              const inset = width * 2 - right
              const match = page.text.replace(/\s/g, '').match(/[-−–]?\$[\d,]+$/)
              if (match && inset >= (menu ? 4 : 46) && inset <= (menu ? 28 : 72))
                result.amount = parseBalance(match[0])
            })
          }
        }
      }
      frames.push({ time: current, feed: feedRead, wallet: walletRead, menu: menu !== null })
      // A frame adds at most two jobs. Stop pulling video before retaining more crops.
      if (pending.size >= 20) {
        timing.decodeMs += performance.now() - decodeStarted
        while (pending.size >= 20) await abortable(Promise.race(pending), running)
        decodeStarted = performance.now()
      }
    }
    timing.decodeMs += performance.now() - decodeStarted
    running.throwIfAborted()
    if (!decoded) throw Error('No video samples could be decoded.')
    progress(duration, duration, 'Finishing timeline')
    await abortable(Promise.all(pending), running)
    running.throwIfAborted()
    for (const frame of frames.sort((a, b) => a.time - b.time)) {
      events.add(frame.time, frame.feed.rows, frame.menu)
      money.add(frame.time, frame.wallet.amount, frame.wallet.required)
    }
    const result = { events: events.finish(), money: money.points, duration }
    timing.totalMs = performance.now() - started
    console.info('Wardogs Markers scan timing', timing)
    return result
  } catch (error) {
    running.throwIfAborted()
    throw error
  } finally {
    signal.removeEventListener('abort', cancel)
    stop.abort()
    await scheduler.terminate()
  }
}
