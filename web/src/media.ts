import {
  Input,
  BlobSource,
  MP4,
  QTFF,
  MATROSKA,
  WEBM,
  Conversion,
  Output,
  BufferTarget,
  Mp4OutputFormat,
} from 'mediabunny'

export function openVideo(file: File) {
  return new Input({ formats: [MP4, QTFF, WEBM, MATROSKA], source: new BlobSource(file) })
}
export async function clip(
  file: File,
  start: number,
  end: number,
  signal: AbortSignal,
  onProgress: (n: number) => void,
) {
  const input = openVideo(file)
  const target = new BufferTarget()
  let conversion: Conversion | undefined
  const stop = () => {
    if (conversion) void conversion.cancel().catch(() => {})
    else input.dispose()
  }
  signal.addEventListener('abort', stop, { once: true })
  try {
    signal.throwIfAborted()
    const video = await input.getPrimaryVideoTrack()
    if (!video) throw Error('No video track in this recording.')
    const origin = await video.getFirstTimestamp()
    conversion = await Conversion.init({
      input,
      output: new Output({ target, format: new Mp4OutputFormat() }),
      trim: { start: start + origin, end: end + origin },
      tracks: 'all',
      showWarnings: false,
      // Allow compressed audio its decoder pre-roll while keeping audio/video
      // in sync. A video keyframe farther away triggers an accurate video trim.
      copy: { mode: 'preferred', boundaryTolerance: 0.25, shiftTolerance: 0.25 },
    })
    signal.throwIfAborted()
    if (
      !conversion.isValid ||
      conversion.discardedTracks.some(({ track }) => track.isAudioTrack() || track.isVideoTrack())
    )
      throw Error(
        'This browser cannot put every video and audio track into an MP4. Use the Windows app to keep the original sound.',
      )
    conversion.onProgress = onProgress
    await conversion.execute()
    signal.throwIfAborted()
    return new Blob([target.buffer!], { type: 'video/mp4' })
  } finally {
    signal.removeEventListener('abort', stop)
    input.dispose()
  }
}
