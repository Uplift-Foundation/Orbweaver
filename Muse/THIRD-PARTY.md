# Third-party material in `Muse/`

## muse-cli (MIT)

The Muse gateway protocol implemented here was learned from [nikships/muse-cli](https://github.com/nikships/muse-cli) at commit `2ff43b482ebd690eb8d863f88929489091ce7e3f`: its `docs/PROTOCOL.md`, its `gateway.py`, and the two protobuf `FileDescriptorProto` blobs (`desc0.bin`, `desc1.bin`) it extracted from the muse.ai web client. No muse-cli code is compiled into Orbweaver and none runs at build or run time. The message schema in `MuseProto.cs` is a hand-written C# rendering of those descriptors, and the golden bytes in `tests/UnitTests/Muse/MuseProtoTests.cs` were produced from them with the reference protobuf library.

```
MIT License

Copyright (c) 2026 Nik Ships

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## cacophony test vectors (Unlicense)

`tests/UnitTests/Muse/MuseNoiseTests.cs` embeds the `Noise_XX_25519_AESGCM_SHA256` vector from [haskell-cryptography/cacophony](https://github.com/haskell-cryptography/cacophony), `vectors/cacophony.txt`, at commit `8ee9d41e34a1a596cfa3ab12aa4069ff87dc1247`. The repository is released under the Unlicense.
