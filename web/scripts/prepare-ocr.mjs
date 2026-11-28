import { mkdir, copyFile } from 'node:fs/promises'
const out = new URL('../public/ocr/', import.meta.url)
await mkdir(out, { recursive: true })
// The portable non-threaded LSTM core embeds its WebAssembly binary.
for (const [source, name] of [
  ['tesseract.js/dist/worker.min.js', 'worker.min.js'],
  ['tesseract.js-core/tesseract-core-lstm.wasm.js', 'core.wasm.js'],
  ['tesseract.js-core/tesseract-core-simd-lstm.wasm.js', 'core-simd.wasm.js'],
  ['@tesseract.js-data/eng/4.0.0_best_int/eng.traineddata.gz', 'eng.traineddata.gz'],
  ['tesseract.js/LICENSE.md', 'Tesseract-LICENSE.txt'],
  ['tesseract.js-core/LICENSE', 'Core-LICENSE.txt'],
  ['mediabunny/LICENSE', 'Mediabunny-LICENSE.txt'],
])
  await copyFile(new URL('../node_modules/' + source, import.meta.url), new URL(name, out))
