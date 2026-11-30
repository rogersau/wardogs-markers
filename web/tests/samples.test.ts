import { afterEach, expect, it, vi } from 'vitest'
import { MP4, type InputVideoTrack } from 'mediabunny'
import { disposablePicture, hudSamples, sampleTime, scanSamples } from '../src/samples'

// Six pictures per second, with independent B pictures between references.
const fixture = vi.hoisted(() => ({
  fallback: [] as number[],
  decoded: [] as number[],
  omit: -1,
  split: false,
  configurations: [] as (HardwareAcceleration | undefined)[],
  closed: 0,
}))
vi.mock('mediabunny', async (original) => {
  const lib = await original<typeof import('mediabunny')>()
  const packets = Array.from({ length: 12 }, (_, i) => ({
    timestamp: i / 6,
    microsecondTimestamp: Math.trunc((i * 1e6) / 6),
    sequenceNumber: i,
    sideData: {},
    data: Uint8Array.of(0, 0, 0, 2, i === 0 ? 0x65 : i % 3 === 0 ? 0x61 : 1, 128),
    toEncodedVideoChunk() {
      return { id: i, timestamp: this.microsecondTimestamp }
    },
  }))
  return {
    ...lib,
    EncodedPacketSink: class {
      getKeyPacket(t: number) {
        return packets[fixture.split ? 3 * Math.floor(t * 2 + 1e-9) : 0]
      }
      getNextKeyPacket(key: { sequenceNumber: number }) {
        const p = fixture.split && packets[key.sequenceNumber + 3]
        // Container timestamp rounding puts the boundary sample on the following key.
        return p ? { ...p, timestamp: p.timestamp + Number.EPSILON } : null
      }
      getPacket(t: number) {
        return packets[Math.floor(t * 6 + 1e-9)]
      }
      async *packets(key: { sequenceNumber: number }, next?: { sequenceNumber: number }) {
        yield* packets.slice(key.sequenceNumber, next?.sequenceNumber)
      }
    },
    VideoSample: class {
      constructor(readonly frame: { timestamp: number }) {}
      get microsecondTimestamp() {
        return this.frame.timestamp
      }
      close() {}
      setRotation() {}
      setFlip() {}
    },
    VideoSampleSink: class {
      async *samplesAtTimestamps(ts: Iterable<number>) {
        for (const t of ts) {
          fixture.fallback.push(t)
          yield null
        }
      }
    },
  }
})
afterEach(() => {
  vi.unstubAllGlobals()
  fixture.fallback = []
  fixture.decoded = []
  fixture.omit = -1
  fixture.split = false
  fixture.configurations = []
  fixture.closed = 0
})

function testTrack() {
  const track = {
    getCodec: () => 'avc',
    getDisplayHeight: async () => 1080,
    input: { getFormat: () => MP4 },
    getRotation: () => 0,
    getFlip: () => false,
    getDecoderConfig: () => ({
      codec: 'avc1.42001e',
      colorSpace: {
        transfer: 'bt709',
        matrix: 'bt709',
        primaries: 'bt709',
        fullRange: false,
      },
      // Baseline SPS, POC type zero, one macroblock, frame_mbs_only_flag set.
      description: Uint8Array.of(1, 66, 0, 30, 255, 225, 0, 6, 103, 66, 0, 30, 0xfb, 0xc0),
    }),
  } as unknown as InputVideoTrack
  vi.stubGlobal(
    'VideoDecoder',
    class {
      state = 'configured'
      decodeQueueSize = 0
      constructor(private callbacks: { output: (frame: unknown) => void }) {}
      configure(config: VideoDecoderConfig) {
        fixture.configurations.push(config.hardwareAcceleration)
      }
      close() {
        this.state = 'closed'
        fixture.closed++
      }
      flush() {}
      decode(c: { id: number; timestamp: number }) {
        fixture.decoded.push(c.id)
        if (c.id !== fixture.omit) this.callbacks.output({ timestamp: c.timestamp, close() {} })
      }
    },
  )
  return track
}

it.each([false, true])(
  'preserves query order and resumes precisely after a missing decoded picture (%s)',
  async (missing) => {
    const track = testTrack()
    if (missing) fixture.omit = 5
    const results = []
    for await (const sample of scanSamples(track, 0, 2, new AbortController().signal))
      results.push(!!sample)
    expect(fixture.decoded).toEqual([0, 1, 3, 5, 6, 7, 9, 11])
    expect(results).toEqual(
      missing ? [true, true, false, false, false, false] : Array(6).fill(true),
    )
    expect(fixture.fallback).toEqual(missing ? [2, 3, 4, 5].map((i) => sampleTime(i, 2)) : [])
  },
)

it.each([false, true])(
  'orders independent crops and resumes at the first unconsumed timestamp (%s)',
  async (fail) => {
    const track = testTrack(),
      controller = new AbortController()
    fixture.split = true
    vi.stubGlobal('navigator', {
      hardwareConcurrency: 16,
      userAgent: 'Windows NT Chrome/152',
    })
    const stamps: number[] = []
    const samples = hudSamples(track, 0, 2, controller.signal, 1080, (sample) => {
      if (fail && sample.microsecondTimestamp >= 1e6) return null
      return { width: sample.microsecondTimestamp } as ImageData
    })
    for await (const sample of samples) {
      if (!sample) throw Error('Unexpected missing sample')
      if ('pixels' in sample) stamps.push(sample.pixels.width)
      else {
        stamps.push(sample.microsecondTimestamp)
        sample.close()
      }
    }
    expect(stamps).toEqual([1, 3, 5, 7, 9, 11].map((i) => Math.trunc((i * 1e6) / 6)))
    expect(fixture.configurations).toEqual(
      fail
        ? ['prefer-hardware', 'prefer-software', undefined]
        : ['prefer-hardware', 'prefer-software'],
    )
    expect(fixture.closed).toBe(fixture.configurations.length)
  },
)

it('cancels both prefetched decoders without starting a fallback decoder', async () => {
  fixture.split = true
  vi.stubGlobal('navigator', {
    hardwareConcurrency: 16,
    userAgent: 'Windows NT Chrome/152',
  })
  const controller = new AbortController()
  const samples = hudSamples(testTrack(), 0, 2, controller.signal, 1080, () => ({}) as ImageData)
  await samples.next()
  controller.abort()
  await expect(samples.next()).rejects.toMatchObject({ name: 'AbortError' })
  expect(fixture.closed).toBe(2)
})

function packet(prefix: number, ...units: number[][]) {
  return Uint8Array.from(
    units.flatMap((unit) => [...Array(prefix - 1).fill(0), unit.length, ...unit]),
  )
}

it('skips only complete, non-reference AVC pictures with known side data', () => {
  const slice = [1, 0x98, 0x33],
    timing = [6, 1, 4, 0, 2, 24, 16, 0x80]
  for (const length of [1, 2, 4]) {
    expect(disposablePicture(packet(length, [9, 1], timing, slice, slice), length)).toBe(true)
    for (const unit of [
      [0x41, 1],
      [0x65, 1],
      [0x67, 1],
      [6, 5, 1, 0, 0x80],
      [6, 1, 0, 1, 0, 0x80],
    ]) {
      expect(disposablePicture(packet(length, slice, unit), length)).toBe(false)
    }
    expect(disposablePicture(packet(length, timing), length)).toBe(false)
    expect(disposablePicture(packet(length, slice).slice(0, -1), length)).toBe(false)
    expect(disposablePicture(packet(length, []), length)).toBe(false)
  }
})

it('keeps the sample inside a partial final third of a second', () => {
  expect(sampleTime(0, 0.1)).toBe(0.05)
  expect(sampleTime(3, 1.2)).toBe(1.1)
})
