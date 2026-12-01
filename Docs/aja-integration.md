# AJA NTV2 Integration

AJA output goes through a small native adapter, `ShowCastAjaAdapter.dll`, built from
`Native/ShowCastAjaAdapter/` against AJA's open-source SDK
([libajantv2](https://github.com/aja-video/libajantv2), MIT). The NTV2 SDK is a C++ class
library, so the adapter exposes a flat C API that `Core/AjaApi.cs` P/Invokes.

> **Status:** written for the **KONA 3G**, builds cleanly, and behaves correctly with no card
> present. **Not yet verified on hardware.**

## Building

Requires Visual Studio / Build Tools with the C++ x64 workload (its bundled CMake is used).

```powershell
pwsh Native/ShowCastAjaAdapter/build.ps1                        # downloads libajantv2 ntv2_18_0_0
pwsh Native/ShowCastAjaAdapter/build.ps1 -NtV2Tag ntv2_17_6_0   # match an older AJA driver
pwsh Native/ShowCastAjaAdapter/build.ps1 -NtV2SourceDir C:\src\libajantv2   # existing checkout
```

The DLL is written to `AJA/ShowCastAjaAdapter.dll`; `ShowCast.csproj` copies it next to
`ShowCast.exe` (and so into the installer) when it exists. It links the C runtime statically
and depends only on Windows system DLLs.

**Driver compatibility:** the KONA 3G is end-of-life in AJA's SDK. Install the newest AJA
driver (Desktop Software) that still lists the KONA 3G, and build the adapter with the
libajantv2 tag matching that driver's major version if `ntv2_18_0_0` doesn't work with it.

## C API (`AJA_ADAPTER_API_VERSION` 2)

All flags are `int` (never C++ `bool`, which would mis-marshal as a 4-byte Win32 `BOOL`).

```c
int   aja_api_version(void);            // must equal AjaApi.ExpectedApiVersion
int   aja_initialize(void);             // 1 = OK
void  aja_shutdown(void);
int   aja_device_count(void);
void  aja_device_name(int index, char* buf, int bufLen);          // e.g. "Kona3G - 0"
void* aja_open(int deviceIndex, int width, int height, int fpsN, int fpsD,
               char* errBuf, int errBufLen);                       // NULL + message on failure
void  aja_close(void* handle);
int   aja_submit_frame(void* handle, const uint8_t* bgra, int byteCount); // 0 OK, <0 error
```

`aja_submit_frame` **blocks** until the card has a free buffer, so the card's output clock
paces ShowCast's render loop. Error codes: -1 bad args, -2 status query failed, -3 DMA
transfer failed, -4 card stalled (~1 s with no free buffer), -5 exception.

## How the card is configured

- **Formats:** 1080p 23.98/24/25/29.97/30/50/59.94/60 (50+ as 3G Level A) and
  720p 23.98/25/50/59.94/60. Each is checked against the device's capabilities.
- **Pixels:** ShowCast's BGRA goes straight into an `NTV2_FBF_ARGB` FrameStore (stored
  B,G,R,A in memory) with no CPU conversion.
- **Colour:** the card's CSC converts RGB→YCbCr with the Rec.709 matrix, full-range RGB in.
- **Routing:** FrameStore 1 (RGB) → CSC 1 → SDI Out 1, mirrored to SDI Out 2, HDMI and
  analog out where present.
- **Reference:** locks to the REF input when a signal is detected there, else free-runs.
- **Ownership:** acquires the device exclusively and sets OEM task mode (so AJA's retail
  services don't re-route it); both are restored on close. Close AJA Control Room before
  starting ShowCast output.
- **Playout:** AutoCirculate with a 4-frame ring (~133 ms latency at 29.97), started once
  2 frames are queued.

## Things to check on first hardware run

1. Console shows `[AJA:<screen>] Output on 'Kona3G - 0' as 1920x1080p29.97`, or a clear error.
2. Colours are right. If red and blue are swapped, change `NTV2_FBF_ARGB` to `NTV2_FBF_ABGR`.
3. Levels look right on a scope. If blacks are crushed or lifted, try `NTV2_CSC_RGB_RANGE_SMPTE`.
4. Motion is smooth and there are no `aja_submit_frame failed` lines.
5. Genlocked to house reference, if one is connected.
