import { hud } from './wallet'

export function surface(w: number, h: number, willReadFrequently = true) {
  const canvas = new OffscreenCanvas(w, h)
  const ctx = canvas.getContext('2d', { willReadFrequently })!
  function gray() {
    const pixels = ctx.getImageData(0, 0, w, h).data,
      out = new Uint8Array(w * h)
    for (let i = 0; i < out.length; i++)
      out[i] = (77 * pixels[4 * i] + 150 * pixels[4 * i + 1] + 29 * pixels[4 * i + 2]) >> 8
    return out
  }
  return { canvas, ctx, gray }
}

// Preserve the wallet's original RGB pixels. Canvas PNG encoding can wait for
// an idle task in background tabs even when this tiny crop is ready to read.
export function walletImage(ctx: OffscreenCanvasRenderingContext2D) {
  const { width, height } = ctx.canvas
  const rgba = ctx.getImageData(0, 0, width, height).data
  const rgb = new Uint8Array(width * height * 3)
  for (let src = 0, dest = 0; src < rgba.length; src += 4) {
    // Unused space to the right of a narrow menu box is transparent padding.
    const opaque = rgba[src + 3] !== 0
    rgb[dest++] = opaque ? rgba[src] : 255
    rgb[dest++] = opaque ? rgba[src + 1] : 255
    rgb[dest++] = opaque ? rgba[src + 2] : 255
  }
  return new Blob([`P6\n${width} ${height}\n255\n`, rgb])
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
export function rewardStrip(gray: Uint8Array, width: number, pixels: Uint8Array<ArrayBuffer>) {
  const height = gray.length / width
  pixels.fill(255)
  const background = new Uint8Array(width)
  const whiteBox = new Uint8Array(width)
  let bottom = 0
  for (let row = 0; ; row++) {
    const center = Math.round((hud.firstRow + row * hud.rowSpacing) * hud.zoom)
    if (center + 14 >= height) break
    // Labels and amounts end in the same right-aligned column. Look for
    // several narrow, bright strokes on at least two lines through the row.
    let lines = 0
    for (let y = center - 6; y <= center + 6 && lines < 2; y += 2) {
      let strokes = 0
      for (let x = width - 224; x < width - 72; x += 2) {
        const i = y * width + x
        if (gray[i] > 115 && gray[i] - Math.max(gray[i - 4], gray[i + 4]) > 24 && ++strokes >= 3) {
          lines++
          break
        }
      }
    }
    if (lines < 2) continue
    bottom = center + 20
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
      background[x] = textured ? (above + below) >> 1 : Math.min(above, below)
      // The initial cash payout uses dark digits on a white rectangle.
      // Its two pale borders survive even when the scenery outside is dark.
      whiteBox[x] =
        x > width - 210 &&
        Math.min(gray[(center - 12) * width + x], gray[(center + 11) * width + x]) > 200
          ? 1
          : 0
    }
    for (let y = center - 13; y <= center + 13; y++) {
      const rowOffset = y * width
      for (let x = 4; x < width - 72; x++) {
        const at = rowOffset + x
        const box = whiteBox[x] !== 0
        const stroke = box ? 230 - gray[at] : gray[at] - background[x] - 10
        const ink = Math.max(0, Math.min(255, stroke * (box ? 1.3 : 3)))
        pixels[at] = 255 - ink
      }
    }
  }
  if (!bottom) return null
  // Binary PGM is already the grayscale layout OCR needs. Keep the original
  // row positions and bypass a canvas PNG encode/decode for each changed strip.
  bottom = Math.min(bottom, height)
  return new Blob([`P5\n${width} ${bottom}\n255\n`, pixels.subarray(0, width * bottom)])
}
