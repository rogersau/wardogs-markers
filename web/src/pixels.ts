import { hud } from './wallet'

export function surface(w: number, h: number) {
  const canvas = new OffscreenCanvas(w, h)
  const ctx = canvas.getContext('2d', { willReadFrequently: true })!
  function gray() {
    const pixels = ctx.getImageData(0, 0, w, h).data,
      out = new Uint8Array(w * h)
    for (let i = 0; i < out.length; i++)
      out[i] = (77 * pixels[4 * i] + 150 * pixels[4 * i + 1] + 29 * pixels[4 * i + 2]) >> 8
    return out
  }
  return { canvas, ctx, gray }
}
// Compare small tiles against the last recognized strip. A single changed
// reward can occupy less than one percent of the entire crop.
export function changed(a: Uint8Array, b: Uint8Array | undefined, width: number) {
  if (!b) return true
  const height = a.length / width
  for (let y = 0; y < height; y += 12)
    for (let x = 0; x < width; x += 24) {
      let n = 0
      for (let j = y; j < Math.min(y + 12, height); j += 2)
        for (let i = x; i < Math.min(x + 24, width); i += 3) {
          if (Math.abs(a[j * width + i] - b[j * width + i]) > 16 && ++n >= 3) return true
        }
    }
  return false
}
export function hasText(
  gray: Uint8Array,
  w: number,
  h: number,
  rightMargin = 65,
  minimumEdges = 7,
) {
  for (let y = 5; y < h - 5; y += 2) {
    let edges = 0
    for (let x = 4; x < w - rightMargin; x += 2) {
      const i = y * w + x
      if (
        gray[i] > 120 &&
        gray[i] - Math.min(gray[i - 4], gray[i + 4]) > 30 &&
        ++edges >= minimumEdges
      )
        return true
    }
  }
  return false
}
export function payoutFlash(gray: Uint8Array, w: number, h: number, center: number) {
  for (
    let y = Math.max(23, Math.round(center) - 6);
    y <= Math.min(h - 24, Math.round(center) + 6);
    y += 2
  ) {
    let bright = 0
    for (let x = w - 137; x < w - 92; x += 2) {
      const top = gray[(y - 12) * w + x],
        bottom = gray[(y + 11) * w + x]
      if (
        top > 200 &&
        bottom > 195 &&
        top - gray[(y - 22) * w + x] > 40 &&
        bottom - gray[(y + 22) * w + x] > 40
      )
        bright++
    }
    if (bright >= 17) return true
  }
  return false
}
// Reward letters occupy fixed rows. Subtract the scenery immediately above
// and below each row and keep the original coordinates for stacked rewards.
export function contrastFeed(gray: Uint8Array, image: ImageData) {
  const { width, height } = image
  const pixels = new Uint32Array(image.data.buffer)
  pixels.fill(0xffffffff)
  for (let row = 0; ; row++) {
    const center = Math.round((hud.firstRow + row * hud.rowSpacing) * hud.zoom)
    if (center + 14 >= height) break
    // Sample the backdrop between rows. On moving scenery, interpolate the
    // background under the text. A flat HUD needs less subtraction for faint ink.
    let low = 255,
      high = 0
    for (let x = 8; x < width - 72; x += 16) {
      const value = gray[(center - 14) * width + x]
      low = Math.min(low, value)
      high = Math.max(high, value)
    }
    const textured = high - low > 32
    for (let x = 4; x < width - 72; x++) {
      const above = gray[(center - 14) * width + x],
        below = gray[(center + 14) * width + x]
      const background = textured ? (above + below) >> 1 : Math.min(above, below)
      for (let y = center - 13; y <= center + 13; y++) {
        const at = y * width + x
        const ink = Math.max(0, Math.min(255, (gray[at] - background - 10) * 3))
        pixels[at] = 0xff000000 | ((255 - ink) * 0x010101)
      }
    }
  }
}
