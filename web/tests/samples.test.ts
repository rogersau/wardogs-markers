import { afterEach, expect, it, vi } from 'vitest'
import { MP4, type InputVideoTrack } from 'mediabunny'
import { disposablePicture, sampleTime, scanSamples } from '../src/samples'

// Six pictures per second, with independent B pictures between references.
const fixture = vi.hoisted(() => ({
  fallback: [] as number[],
  decoded: [] as number[],
  omit: -1,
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
      getKeyPacket() {
        return packets[0]
      }
      getNextKeyPacket() {
        return null
      }
      getPacket(t: number) {
        return packets[Math.floor(t * 6 + 1e-9)]
      }
      async *packets() {
        yield* packets
      }
    },
    VideoSample: class {
      constructor(readonly frame: { timestamp: number }) {}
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
})

it.each([false, true])(
  'preserves query order and resumes precisely after a missing decoded picture (%s)',
  async (missing) => {
    const track = {
      input: { getFormat: () => MP4 },
      getRotation: () => 0,
      getFlip: () => false,
      getDecoderConfig: () => ({
        codec: 'avc1.42001e',
        colorSpace: { transfer: 'bt709', matrix: 'bt709', primaries: 'bt709', fullRange: false },
        // Baseline SPS, POC type zero, one macroblock, frame_mbs_only_flag set.
        description: Uint8Array.of(1, 66, 0, 30, 255, 225, 0, 6, 103, 66, 0, 30, 0xfb, 0xc0),
      }),
    } as unknown as InputVideoTrack
    if (missing) fixture.omit = 5
    vi.stubGlobal(
      'VideoDecoder',
      class {
        state = 'configured'
        decodeQueueSize = 0
        constructor(private callbacks: { output: (frame: unknown) => void }) {}
        configure() {}
        close() {
          this.state = 'closed'
        }
        flush() {}
        decode(c: { id: number; timestamp: number }) {
          fixture.decoded.push(c.id)
          if (c.id !== fixture.omit) this.callbacks.output({ timestamp: c.timestamp, close() {} })
        }
      },
    )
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
