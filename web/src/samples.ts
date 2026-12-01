import {
  EncodedPacketSink,
  MP4,
  QTFF,
  VideoSample,
  VideoSampleSink,
  type InputVideoTrack,
} from 'mediabunny'

// Read frame_mbs_only_flag from the AVC configuration. Field pictures can share
// one displayed frame, so use the standard decoder for interlaced or unfamiliar SPSs.
function progressive(config: Uint8Array) {
  if (config[0] !== 1 || (config[5] & 31) !== 1) return false
  const end = 8 + config[6] * 256 + config[7]
  if (end > config.length || (config[8] & 31) !== 7) return false
  const rbsp: number[] = []
  for (let i = 9; i < end; i++) {
    if (i >= 11 && config[i] === 3 && !config[i - 1] && !config[i - 2]) continue
    rbsp.push(config[i])
  }
  let pos = 24
  function bits(n: number) {
    if (pos + n > rbsp.length * 8) throw Error('Truncated SPS')
    let value = 0
    while (n-- > 0) {
      value = value * 2 + ((rbsp[pos >> 3] >> (7 - (pos & 7))) & 1)
      pos++
    }
    return value
  }
  function ue() {
    let n = 0
    while (!bits(1)) if (++n > 24) throw Error('Invalid SPS')
    return 2 ** n - 1 + bits(n)
  }
  try {
    ue() // SPS id
    if (rbsp[0] === 100) {
      if (ue() !== 1 || ue() !== 0 || ue() !== 0) return false // 8-bit 4:2:0
      bits(1)
      if (bits(1)) return false // custom scaling lists
    } else if (![66, 77, 88].includes(rbsp[0])) return false
    ue() // log2_max_frame_num_minus4
    const order = ue()
    if (order === 0) ue()
    else if (order !== 2) return false
    ue()
    bits(1)
    ue()
    ue() // reference count, gaps flag, width and height
    return bits(1) === 1
  } catch {
    return false
  }
}

export const sampleTime = (index: number, duration: number) =>
  (index / 3 + Math.min((index + 1) / 3, duration)) / 2

// AVC length-prefixed NAL units. Discard only ordinary non-reference slices and
// their delimiter, filler or single picture-timing SEI. Keep unknown extensions.
export function disposablePicture(data: Uint8Array, lengthSize: number) {
  if (lengthSize !== 1 && lengthSize !== 2 && lengthSize !== 4) return false
  let slice = false
  for (let i = 0; i < data.length; ) {
    if (i + lengthSize > data.length) return false
    let n = 0
    for (let j = 0; j < lengthSize; j++) n = n * 256 + data[i++]
    if (!n || i + n > data.length) return false
    const header = data[i]
    if (header === 1) slice = true
    else if (header === 6) {
      if (n < 4 || data[i + 1] !== 1 || data[i + 2] !== n - 4 || data[i + n - 1] !== 0x80)
        return false
    } else if (header !== 9 && header !== 12) return false
    i += n
  }
  return slice
}

interface DecodeLane {
  acceleration: HardwareAcceleration
  reserve: (start: number, end: number) => Promise<boolean>
  index: number
}

/** Yield the same presentation samples as samplesAtTimestamps, including held VFR frames. */
export async function* scanSamples(
  track: InputVideoTrack,
  origin: number,
  duration: number,
  signal: AbortSignal,
  start = 0,
  lane?: DecodeLane,
) {
  const count = Math.ceil(duration * 3)
  const time = (i: number) => origin + sampleTime(i, duration)
  let index = start
  const config = await track.getDecoderConfig()
  if (
    config?.codec.startsWith('avc1.') &&
    config.description instanceof Uint8Array &&
    progressive(config.description) &&
    config.colorSpace?.transfer === 'bt709' &&
    config.colorSpace.matrix === 'bt709' &&
    config.colorSpace.primaries === 'bt709' &&
    typeof config.colorSpace.fullRange === 'boolean' &&
    !/Android/i.test(navigator.userAgent) &&
    [MP4, QTFF].includes(await track.input.getFormat())
  ) {
    const lengthSize = 1 + (config.description[4] & 3)
    const packets = new EncodedPacketSink(track)
    const rotation = await track.getRotation(),
      flip = await track.getFlip()
    const wanted = new Set<number>(),
      pictures = new Map<number, VideoFrame>()
    let failure: Error | undefined
    let wake: (() => void) | undefined
    const decoder = new VideoDecoder({
      output(frame) {
        if (wanted.has(frame.timestamp) && !pictures.has(frame.timestamp))
          pictures.set(frame.timestamp, frame)
        else frame.close()
      },
      error(error) {
        failure = error
        wake?.()
      },
    })
    decoder.ondequeue = () => wake?.()
    const close = () => {
      if (decoder.state !== 'closed') decoder.close()
      wake?.()
    }
    signal.addEventListener('abort', close, { once: true })
    try {
      decoder.configure(lane ? { ...config, hardwareAcceleration: lane.acceleration } : config)
      while (index < count) {
        signal.throwIfAborted()
        const key = await packets.getKeyPacket(time(index), { verifyKeyPackets: true })
        if (!key) break
        const next = await packets.getNextKeyPacket(key, { metadataOnly: true })
        // Bound the lookahead and number of retained pictures even for a file
        // with a single enormous GOP. The standard streaming sink handles these.
        if (index + 24 < count && (!next || time(index + 24) < next.timestamp)) break
        const stamps: number[] = []
        let lastSequence = key.sequenceNumber
        for (let i = index; i < count && (!next || time(i) < next.timestamp); i++) {
          const p = await packets.getPacket(time(i), { metadataOnly: true })
          if (
            !p ||
            p.sequenceNumber < key.sequenceNumber ||
            (next && p.sequenceNumber >= next.sequenceNumber)
          )
            break
          stamps.push(p.microsecondTimestamp)
          wanted.add(p.microsecondTimestamp)
          lastSequence = Math.max(lastSequence, p.sequenceNumber)
        }
        if (!stamps.length) break
        // Reserve matched packets. Timestamp rounding can put a boundary
        // sample in the next group even when its requested time is just earlier.
        if (lane && !(await lane.reserve(index, index + stamps.length))) {
          index += stamps.length
          wanted.clear()
          continue
        }
        let emitted = 0
        function* available() {
          while (emitted < stamps.length) {
            const stamp = stamps[emitted]
            const frame = pictures.get(stamp)
            if (!frame) break
            const repeated = stamps[emitted + 1] === stamp
            const sample = new VideoSample(repeated ? frame.clone() : frame)
            if (!repeated) pictures.delete(stamp)
            sample.setRotation(rotation)
            sample.setFlip(flip)
            emitted++
            if (lane) lane.index = index
            index++
            yield sample
          }
        }
        for await (const packet of packets.packets(key, next ?? undefined)) {
          signal.throwIfAborted()
          if (failure) throw failure
          if (packet.sideData.alpha) throw Error('Separate alpha track')
          if (
            wanted.has(packet.microsecondTimestamp) ||
            !disposablePicture(packet.data, lengthSize)
          ) {
            decoder.decode(packet.toEncodedVideoChunk())
          }
          if (decoder.decodeQueueSize >= 24) {
            // Wait for capacity without flushing the decoder's reference frames.
            await new Promise<void>((resolve) => {
              wake = resolve
            })
            wake = undefined
          }
          yield* available()
          if (packet.sequenceNumber >= lastSequence) break
        }
        await decoder.flush()
        yield* available()
        if (emitted !== stamps.length) break
        wanted.clear()
      }
    } catch {
      signal.throwIfAborted()
      // Resume at the first outstanding timestamp on unsupported bitstreams.
    } finally {
      signal.removeEventListener('abort', close)
      close()
      for (const frame of pictures.values()) frame.close()
    }
  }
  if (index < count) {
    if (lane) throw Error('Resume with the standard video reader')
    function* remaining() {
      for (let i = index; i < count; i++) yield time(i)
    }
    yield* new VideoSampleSink(track).samplesAtTimestamps(remaining())
  }
}

/** Decode independent keyframe groups on two processors and deliver small crops in timeline order. */
export async function* hudSamples(
  track: InputVideoTrack,
  origin: number,
  duration: number,
  signal: AbortSignal,
  referenceHeight: number,
  readNative: (sample: VideoSample) => ImageData | null,
) {
  let consumed = 0
  if (
    navigator.hardwareConcurrency >= 12 &&
    /Windows NT.*Chrom(?:e|ium)\//.test(navigator.userAgent) &&
    (await track.getCodec()) === 'avc' &&
    [MP4, QTFF].includes(await track.input.getFormat()) &&
    (await track.getDisplayHeight().catch(() => null)) === referenceHeight
  ) {
    const stop = new AbortController()
    const cancel = () => stop.abort(signal.reason)
    signal.throwIfAborted()
    signal.addEventListener('abort', cancel, { once: true })
    let reserved = 0,
      finished = 0
    const ready = new Map<number, ImageData>()
    let wake!: () => void
    let changed = new Promise<void>((resolve) => {
      wake = resolve
    })
    function notify() {
      wake()
      changed = new Promise<void>((resolve) => {
        wake = resolve
      })
    }
    stop.signal.addEventListener('abort', notify, { once: true })
    async function reserve(start: number, end: number) {
      // Limit lookahead to 32 samples plus one keyframe group (at most 24).
      while (start >= consumed + 32 && !stop.signal.aborted) await changed
      stop.signal.throwIfAborted()
      if (start < reserved) return false
      if (start !== reserved) throw Error('Gap between keyframe groups')
      reserved = end
      return true
    }
    async function produce(acceleration: HardwareAcceleration) {
      const lane = { acceleration, reserve, index: 0 }
      try {
        for await (const sample of scanSamples(track, origin, duration, stop.signal, 0, lane)) {
          try {
            const pixels = sample && readNative(sample)
            if (!pixels) throw Error('Frame needs the standard HUD crop')
            ready.set(lane.index, pixels)
          } finally {
            sample?.close()
          }
          notify()
        }
      } catch {
        // Resume below at the first unconsumed timestamp on a codec or crop failure.
        stop.abort()
      } finally {
        finished++
        notify()
      }
    }
    const producers = [produce('prefer-hardware'), produce('prefer-software')]
    try {
      while (!stop.signal.aborted) {
        const pixels = ready.get(consumed)
        if (pixels) {
          ready.delete(consumed++)
          notify()
          yield { pixels }
        } else if (finished === producers.length) break
        else await changed
      }
      signal.throwIfAborted()
    } finally {
      stop.abort()
      await Promise.all(producers)
      signal.removeEventListener('abort', cancel)
    }
  }
  if (consumed < Math.ceil(duration * 3))
    yield* scanSamples(track, origin, duration, signal, consumed)
}
