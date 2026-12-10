import {readFileSync} from 'node:fs';
import vm from 'node:vm';
import {createHash} from 'node:crypto';
const source = readFileSync('Jellyfin.Plugin.MediaUpload/Web/uploadPage.js', 'utf8').split('export default')[0];
const context = vm.createContext({Uint8Array, Uint32Array, DataView, Blob});
vm.runInContext(source + '; globalThis.hashFactory = createSha256;', context);
for (const size of [0,1,55,56,63,64,65,1024,1048577]) {
  const data = Buffer.alloc(size); for (let i=0;i<size;i++) data[i] = i % 251;
  const hash = context.hashFactory();
  for (let offset=0;offset<size;offset+=37) hash.update(data.subarray(offset,offset+37));
  const expected = createHash('sha256').update(data).digest('hex');
  if (hash.finish() !== expected) throw new Error(`SHA-256 mismatch at ${size} bytes`);
}
console.log('SHA256_KNOWN_VECTORS_OK incremental boundaries, empty input, multi-megabyte');
