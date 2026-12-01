// ShowCastAjaAdapter — flat C API over the AJA NTV2 SDK (libajantv2) for ShowCast.
//
// ShowCast renders 8-bit BGRA frames. On AJA hardware NTV2_FBF_ARGB is stored in memory as
// B,G,R,A (see RGBAlphaPixel in ntv2videodefines.h), so frames are DMA'd as-is into an RGB
// FrameStore, and the card's CSC converts RGB→YCbCr (Rec.709, full-range RGB) for SDI/HDMI.
//
// Signal path (channel 1):  FrameStore1 (RGB) → CSC1 → SDI Out 1  (+ SDI Out 2, HDMI, analog)
//
// Playout uses AutoCirculate. aja_submit_frame blocks until the card has a free buffer, so the
// card's output clock paces the caller. Every exported function catches all exceptions — none
// may cross the C boundary into .NET.
//
// Written against libajantv2 ntv2_18_0_0 for KONA 3G. NOT YET VERIFIED ON HARDWARE.

#include "ntv2card.h"
#include "ntv2devicescanner.h"
#include "ntv2formatdescriptor.h"
#include "ntv2signalrouter.h"
#include "ntv2utils.h"
#include "ajabase/system/process.h"

#include <cstdio>
#include <cstring>
#include <string>

#if defined(_WIN32)
    #define SC_EXPORT extern "C" __declspec(dllexport)
#else
    #define SC_EXPORT extern "C" __attribute__((visibility("default")))
#endif

// Bump when the exported signatures change; must match AjaApi.ExpectedApiVersion in C#.
#define AJA_ADAPTER_API_VERSION 2

namespace
{
    const ULWord kAppSignature   = NTV2_FOURCC('S', 'h', 'C', 's');
    const UWord  kRingFrames     = 4;   // AutoCirculate buffers (~133 ms at 29.97)
    const ULWord kStartAfter     = 2;   // frames queued before playout starts
    const int    kMaxVbiWaits    = 30;  // give up on a stalled card after ~1 s

    enum SubmitResult
    {
        kOk              =  0,
        kErrBadArgs      = -1,
        kErrStatus       = -2,
        kErrTransfer     = -3,
        kErrStalled      = -4,
        kErrException    = -5,
    };

    struct AjaOutput
    {
        CNTV2Card       card;
        NTV2Channel     channel        = NTV2_CHANNEL1;
        NTV2TaskMode    savedTaskMode  = NTV2_TASK_MODE_INVALID;
        bool            acquired       = false;
        bool            started        = false;
        ULWord          frameBytes     = 0;
        ULWord          queued         = 0;
        AUTOCIRCULATE_TRANSFER xfer;
    };

    void SetError(char* buf, int len, const std::string& msg)
    {
        if (!buf || len <= 0) return;
        std::snprintf(buf, size_t(len), "%s", msg.c_str());
    }

    int32_t Pid() { return int32_t(AJAProcess::GetPid()); }

    // (width, height, fpsN/fpsD) → NTV2 video format. Progressive only; 1080p50+ uses 3G Level A.
    NTV2VideoFormat ToVideoFormat(int w, int h, int n, int d)
    {
        const bool frac = (d == 1001);
        const int  rate = frac ? n / 1000 : (d == 1 ? n : -1);   // 24/30/60 for fractional

        if (w == 1920 && h == 1080)
        {
            if (frac)
                switch (rate) { case 24: return NTV2_FORMAT_1080p_2398;
                                case 30: return NTV2_FORMAT_1080p_2997;
                                case 60: return NTV2_FORMAT_1080p_5994_A; }
            else
                switch (rate) { case 24: return NTV2_FORMAT_1080p_2400;
                                case 25: return NTV2_FORMAT_1080p_2500;
                                case 30: return NTV2_FORMAT_1080p_3000;
                                case 50: return NTV2_FORMAT_1080p_5000_A;
                                case 60: return NTV2_FORMAT_1080p_6000_A; }
        }
        else if (w == 1280 && h == 720)
        {
            if (frac)
                switch (rate) { case 24: return NTV2_FORMAT_720p_2398;
                                case 60: return NTV2_FORMAT_720p_5994; }
            else
                switch (rate) { case 25: return NTV2_FORMAT_720p_2500;
                                case 50: return NTV2_FORMAT_720p_5000;
                                case 60: return NTV2_FORMAT_720p_6000; }
        }
        return NTV2_FORMAT_UNKNOWN;
    }

    void Teardown(AjaOutput* o)
    {
        if (!o) return;
        if (o->card.IsOpen())
        {
            o->card.AutoCirculateStop(o->channel);
            o->card.UnsubscribeOutputVerticalEvent(o->channel);
            if (o->acquired)
            {
                o->card.ReleaseStreamForApplication(kAppSignature, Pid());
                if (NTV2_IS_VALID_TASK_MODE(o->savedTaskMode))
                    o->card.SetTaskMode(o->savedTaskMode);
            }
            o->card.Close();
        }
        delete o;
    }

    bool Route(AjaOutput* o, NTV2VideoFormat vf)
    {
        CNTV2Card&        card   = o->card;
        const NTV2Channel ch     = o->channel;
        const bool        verify = card.features().HasCrosspointConnectROM();
        int               fails  = 0;

        const NTV2OutputXptID fsRGB  = ::GetFrameStoreOutputXptFromChannel(ch, /*isRGB*/true);
        const NTV2InputXptID  cscIn  = ::GetCSCInputXptFromChannel(ch);
        const NTV2OutputXptID cscYUV = ::GetCSCOutputXptFromChannel(ch, /*isKey*/false, /*isRGB*/false);
        const NTV2Standard    std    = ::GetNTV2StandardFromVideoFormat(vf);

        card.ClearRouting();
        if (!card.Connect(cscIn, fsRGB, verify)) fails++;

        // Primary SDI output for this channel.
        if (card.features().HasBiDirectionalSDI()) card.SetSDITransmitEnable(ch, true);
        if (!card.Connect(::GetSDIOutputInputXpt(ch), cscYUV, verify)) fails++;
        card.SetSDIOutputStandard(ch, std);

        // Mirror onto the remaining SDI outputs (KONA 3G has two dedicated SDI outs).
        const UWord numSdiOut = card.features().GetNumVideoOutputs();
        for (UWord i = 0; i < numSdiOut; i++)
        {
            const NTV2Channel sdi = NTV2Channel(i);
            if (sdi == ch) continue;
            if (card.features().HasBiDirectionalSDI()) continue;   // don't turn inputs into outputs
            if (card.Connect(::GetSDIOutputInputXpt(sdi), cscYUV, verify))
                card.SetSDIOutputStandard(sdi, std);
        }

        if (card.features().GetNumHDMIVideoOutputs() > 0)
            card.Connect(::GetOutputDestInputXpt(NTV2_OUTPUTDESTINATION_HDMI1), cscYUV, verify);
        if (card.features().GetNumAnalogVideoOutputs() > 0)
            card.Connect(::GetOutputDestInputXpt(NTV2_OUTPUTDESTINATION_ANALOG1), cscYUV, verify);

        return fails == 0;
    }
}

// ── Exports ──────────────────────────────────────────────────────────────────

SC_EXPORT int aja_api_version(void) { return AJA_ADAPTER_API_VERSION; }

SC_EXPORT int aja_initialize(void)
{
    // libajantv2 needs no global init. Loading this DLL succeeded, so AJA support is available
    // even if no card is installed (device count will be 0).
    return 1;
}

SC_EXPORT void aja_shutdown(void) {}

SC_EXPORT int aja_device_count(void)
{
    try
    {
        int count = 0;
        CNTV2Card card;
        while (count < 16 && CNTV2DeviceScanner::GetDeviceAtIndex(ULWord(count), card))
        {
            card.Close();
            count++;
        }
        return count;
    }
    catch (...) { return 0; }
}

SC_EXPORT void aja_device_name(int index, char* buf, int bufLen)
{
    if (!buf || bufLen <= 0) return;
    buf[0] = '\0';
    try
    {
        CNTV2Card card;
        if (index >= 0 && CNTV2DeviceScanner::GetDeviceAtIndex(ULWord(index), card))
        {
            SetError(buf, bufLen, card.GetDisplayName());   // e.g. "Kona3G - 0"
            card.Close();
        }
    }
    catch (...) {}
}

SC_EXPORT void* aja_open(int deviceIndex, int width, int height, int fpsN, int fpsD,
                          char* err, int errLen)
{
    AjaOutput* o = nullptr;
    try
    {
        const NTV2VideoFormat vf = ToVideoFormat(width, height, fpsN, fpsD);
        if (vf == NTV2_FORMAT_UNKNOWN)
        {
            SetError(err, errLen, "unsupported raster/frame rate " + std::to_string(width) + "x" +
                     std::to_string(height) + " @ " + std::to_string(fpsN) + "/" + std::to_string(fpsD));
            return nullptr;
        }

        o = new AjaOutput();
        CNTV2Card& card = o->card;

        if (deviceIndex < 0 || !CNTV2DeviceScanner::GetDeviceAtIndex(ULWord(deviceIndex), card))
            { SetError(err, errLen, "device not found");  Teardown(o);  return nullptr; }
        if (!card.IsDeviceReady(false))
            { SetError(err, errLen, "device not ready");  Teardown(o);  return nullptr; }
        if (!card.features().CanDoPlayback())
            { SetError(err, errLen, "device is capture-only");  Teardown(o);  return nullptr; }
        if (!card.features().CanDoVideoFormat(vf))
            { SetError(err, errLen, "device doesn't support " + ::NTV2VideoFormatToString(vf));
              Teardown(o);  return nullptr; }
        if (!card.features().CanDoFrameBufferFormat(NTV2_FBF_ARGB))
            { SetError(err, errLen, "device doesn't support 8-bit ARGB frame buffers");
              Teardown(o);  return nullptr; }

        // Some older devices can only play out from FrameStore 2.
        if (!card.features().CanDoFrameStore1Display())
            o->channel = NTV2_CHANNEL2;
        const NTV2Channel ch = o->channel;
        if (UWord(ch) >= card.features().GetNumCSCs())
            { SetError(err, errLen, "no colour-space converter for the output channel");
              Teardown(o);  return nullptr; }

        // Take exclusive ownership; OEM task mode stops AJA's retail services re-routing us.
        card.GetTaskMode(o->savedTaskMode);
        if (!card.AcquireStreamForApplication(kAppSignature, Pid()))
            { SetError(err, errLen, "device is in use by another application (close AJA Control Room etc.)");
              Teardown(o);  return nullptr; }
        o->acquired = true;
        card.SetTaskMode(NTV2_OEM_TASKS);
        if (card.features().CanDoMultiFormat())
            card.SetMultiFormatMode(false);

        // FrameStore setup.
        NTV2ChannelSet enabled;
        card.GetEnabledChannels(enabled);
        card.DisableChannels(enabled);
        card.EnableChannel(ch);
        card.SetMode(ch, NTV2_MODE_DISPLAY);
        card.SetVANCMode(NTV2_VANCMODE_OFF, ch);
        card.SetVideoFormat(vf, false, false, ch);
        card.SetFrameBufferFormat(ch, NTV2_FBF_ARGB);
        card.SubscribeOutputVerticalEvent(ch);

        // RGB → YCbCr: Rec.709 matrix; Skia renders full-range RGB.
        card.SetColorSpaceMatrixSelect(NTV2_Rec709Matrix, ch);
        card.SetColorSpaceRGBBlackRange(NTV2_CSC_RGB_RANGE_FULL, ch);

        // Lock to house reference if one is present on the REF input, else free-run.
        const NTV2VideoFormat refFmt = card.GetReferenceVideoFormat();
        card.SetReference(refFmt != NTV2_FORMAT_UNKNOWN ? NTV2_REFERENCE_EXTERNAL : NTV2_REFERENCE_FREERUN);

        if (!Route(o, vf))
            { SetError(err, errLen, "signal routing failed");  Teardown(o);  return nullptr; }

        const NTV2FormatDescriptor fd(vf, NTV2_FBF_ARGB);
        o->frameBytes = fd.GetTotalRasterBytes();

        card.AutoCirculateStop(ch);
        card.WaitForOutputVerticalInterrupt(ch, 2);
        if (!card.AutoCirculateInitForOutput(ch, kRingFrames))
            { SetError(err, errLen, "AutoCirculateInitForOutput failed");  Teardown(o);  return nullptr; }

        return o;
    }
    catch (const std::exception& ex)
    {
        SetError(err, errLen, std::string("exception: ") + ex.what());
    }
    catch (...)
    {
        SetError(err, errLen, "unknown exception");
    }
    try { Teardown(o); } catch (...) {}
    return nullptr;
}

SC_EXPORT void aja_close(void* handle)
{
    try { Teardown(static_cast<AjaOutput*>(handle)); } catch (...) {}
}

SC_EXPORT int aja_submit_frame(void* handle, const uint8_t* bgra, int byteCount)
{
    auto* o = static_cast<AjaOutput*>(handle);
    if (!o || !bgra || byteCount <= 0 || ULWord(byteCount) < o->frameBytes)
        return kErrBadArgs;
    try
    {
        CNTV2Card& card = o->card;

        // Wait for a free AutoCirculate buffer — this is what paces the caller.
        AUTOCIRCULATE_STATUS status;
        for (int waits = 0; ; waits++)
        {
            if (!card.AutoCirculateGetStatus(o->channel, status)) return kErrStatus;
            if (status.CanAcceptMoreOutputFrames()) break;
            if (waits >= kMaxVbiWaits) return kErrStalled;
            card.WaitForOutputVerticalInterrupt(o->channel);
        }

        o->xfer.SetVideoBuffer(reinterpret_cast<ULWord*>(const_cast<uint8_t*>(bgra)), o->frameBytes);
        if (!card.AutoCirculateTransfer(o->channel, o->xfer)) return kErrTransfer;

        if (!o->started && ++o->queued >= kStartAfter)
        {
            card.AutoCirculateStart(o->channel);
            o->started = true;
        }
        return kOk;
    }
    catch (...) { return kErrException; }
}
