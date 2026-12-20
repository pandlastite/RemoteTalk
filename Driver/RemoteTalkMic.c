/*
 * RemoteTalkMic.c
 *
 * Minimal, dependency-free CoreAudio AudioServerPlugIn virtual microphone
 * driver for RemoteTalk (Chromecast / ATVV Bluetooth voice remotes).
 *
 * macOS 13 / 14 / 15 compliance:
 *   - Publishes a permanent acquired Box object (kObjectID_Box) with
 *     kAudioPlugInPropertyBoxList, kAudioBoxPropertyAcquired = true, and
 *     kAudioBoxPropertyDeviceList = [kObjectID_Device], as required by
 *     out-of-process coreaudiod enumeration on modern macOS.
 *   - Properly filters kAudioObjectPropertyOwnedObjects and
 *     kAudioObjectPropertyControlList by AudioClassID qualifiers.
 *   - Reports kAudioDeviceTransportTypeUSB so voice input tools that filter
 *     out virtual transport devices (e.g. WeType / Doubao) recognize it.
 *   - Input-only default eligibility (Output cannot become system speaker).
 *   - Zero allocations and zero blocking locks on the real-time IO path.
 *   - No AudioServerPlugIn_LoadingConditions key so coreaudiod always loads it.
 */

#include <CoreAudio/AudioServerPlugIn.h>
#include <CoreFoundation/CoreFoundation.h>
#include <dispatch/dispatch.h>
#include <mach/mach_time.h>
#include <math.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

/* {8B9E4D2A-7F13-4C61-A53E-2D0B9C6E41A7} */
#define kDeviceName         CFSTR("RemoteTalk Mic")
#define kDeviceManufacturer CFSTR("RemoteTalk")
#define kBoxUID             CFSTR("com.hungerg.remotetalk.box.v1")
#define kDeviceUID          CFSTR("com.hungerg.remotetalk.mic.v1")
#define kDeviceModelUID     CFSTR("com.hungerg.remotetalk.mic.model.v1")
#define kInputStreamName    CFSTR("RemoteTalk Mic Input")
#define kOutputStreamName   CFSTR("RemoteTalk Mic Output")

#define kObjectID_PlugIn        1
#define kObjectID_Box           2
#define kObjectID_Device        3
#define kObjectID_Stream_Input  4
#define kObjectID_Stream_Output 5
#define kObjectID_Volume_Input  6
#define kObjectID_Mute_Input    7

#define kNumChannels        2
#define kDefaultSampleRate  48000.0
#define kRingBufferFrames   65536   /* Must be power of 2; ~1.36s @ 48kHz */
#define kRingBufferMask     (kRingBufferFrames - 1)
#define kClockPeriodFrames  16384

static const Float64 kSupportedSampleRates[] = { 16000.0, 44100.0, 48000.0 };
static const UInt32  kNumSupportedSampleRates = (UInt32)(sizeof(kSupportedSampleRates) / sizeof(kSupportedSampleRates[0]));

/* Driver state */
typedef struct {
    AudioServerPlugInDriverInterface* vtable;
    _Atomic UInt32                    refCount;
    AudioServerPlugInHostRef          host;

    pthread_mutex_t                   stateMutex;
    Float64                           sampleRate;
    UInt64                            ioClientCount;
    bool                              boxAcquired;
    bool                              inputMuted;
    Float32                           inputVolumeScalar;
    bool                              streamActiveInput;
    bool                              streamActiveOutput;

    /* Clock anchor */
    mach_timebase_info_data_t         timebase;
    Float64                           hostTicksPerFrame;
    UInt64                            anchorHostTime;
    Float64                           anchorSampleTime;
    UInt64                            timestampSeed;

    /* Zero-alloc loopback ring buffer (interleaved Float32 stereo) */
    Float32                           ringBuffer[kRingBufferFrames * kNumChannels];
    _Atomic UInt64                    lastWriteSampleTime;
    _Atomic UInt64                    lastWriteHostTime;
} RTDriverState;

static RTDriverState gState;
static AudioServerPlugInDriverRef gDriverRef = NULL;

/* ========================================================================= */
/* Helpers                                                                   */
/* ========================================================================= */

static void rt_update_ticks_per_frame(void) {
    if (gState.timebase.denom == 0) {
        mach_timebase_info(&gState.timebase);
    }
    Float64 hostTicksPerSecond = 1.0e9 * ((Float64)gState.timebase.denom / (Float64)gState.timebase.numer);
    gState.hostTicksPerFrame = hostTicksPerSecond / gState.sampleRate;
}

static Float32 rt_scalar_to_db(Float32 scalar) {
    if (scalar <= 0.0f) return -96.0f;
    if (scalar >= 1.0f) return 0.0f;
    return 20.0f * log10f(scalar);
}

static Float32 rt_db_to_scalar(Float32 db) {
    if (db <= -96.0f) return 0.0f;
    if (db >= 0.0f) return 1.0f;
    return powf(10.0f, db / 20.0f);
}

static AudioStreamBasicDescription rt_make_asbd(Float64 sampleRate) {
    AudioStreamBasicDescription asbd;
    memset(&asbd, 0, sizeof(asbd));
    asbd.mSampleRate = sampleRate;
    asbd.mFormatID = kAudioFormatLinearPCM;
    asbd.mFormatFlags = kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked;
    asbd.mBytesPerPacket = sizeof(Float32) * kNumChannels;
    asbd.mFramesPerPacket = 1;
    asbd.mBytesPerFrame = sizeof(Float32) * kNumChannels;
    asbd.mChannelsPerFrame = kNumChannels;
    asbd.mBitsPerChannel = 32;
    return asbd;
}

static void rt_write_cfstring(const void* str, UInt32 inDataSize, UInt32* outDataSize, void* outData, OSStatus* err) {
    if (inDataSize < sizeof(CFStringRef)) {
        *err = kAudioHardwareBadPropertySizeError;
        return;
    }
    CFRetain((CFTypeRef)str);
    *((CFStringRef*)outData) = (CFStringRef)str;
    *outDataSize = sizeof(CFStringRef);
    *err = kAudioHardwareNoError;
}

static void rt_write_u32(UInt32 val, UInt32 inDataSize, UInt32* outDataSize, void* outData, OSStatus* err) {
    if (inDataSize < sizeof(UInt32)) {
        *err = kAudioHardwareBadPropertySizeError;
        return;
    }
    *((UInt32*)outData) = val;
    *outDataSize = sizeof(UInt32);
    *err = kAudioHardwareNoError;
}

static void rt_write_f64(Float64 val, UInt32 inDataSize, UInt32* outDataSize, void* outData, OSStatus* err) {
    if (inDataSize < sizeof(Float64)) {
        *err = kAudioHardwareBadPropertySizeError;
        return;
    }
    *((Float64*)outData) = val;
    *outDataSize = sizeof(Float64);
    *err = kAudioHardwareNoError;
}

static void rt_write_f32(Float32 val, UInt32 inDataSize, UInt32* outDataSize, void* outData, OSStatus* err) {
    if (inDataSize < sizeof(Float32)) {
        *err = kAudioHardwareBadPropertySizeError;
        return;
    }
    *((Float32*)outData) = val;
    *outDataSize = sizeof(Float32);
    *err = kAudioHardwareNoError;
}

static bool rt_is_valid_sample_rate(Float64 rate) {
    for (UInt32 i = 0; i < kNumSupportedSampleRates; ++i) {
        if (rate == kSupportedSampleRates[i]) return true;
    }
    return false;
}

static bool rt_matches_class_qualifier(
    AudioClassID objectClass,
    AudioClassID parentClass,
    AudioClassID grandParentClass,
    UInt32 qualSize,
    const void* qualData
) {
    if (qualSize == 0 || qualData == NULL) return true;
    UInt32 count = qualSize / sizeof(AudioClassID);
    const AudioClassID* classes = (const AudioClassID*)qualData;
    for (UInt32 i = 0; i < count; ++i) {
        AudioClassID q = classes[i];
        if (q == objectClass ||
            (parentClass != 0 && q == parentClass) ||
            (grandParentClass != 0 && q == grandParentClass)) {
            return true;
        }
    }
    return false;
}

static UInt32 rt_collect_plugin_owned(UInt32 qualSize, const void* qualData, AudioObjectID* outIDs, UInt32 maxCount) {
    UInt32 n = 0;
    if (rt_matches_class_qualifier(kAudioBoxClassID, kAudioObjectClassID, 0, qualSize, qualData)) {
        if (outIDs && n < maxCount) outIDs[n] = kObjectID_Box;
        n++;
    }
    if (rt_matches_class_qualifier(kAudioDeviceClassID, kAudioObjectClassID, 0, qualSize, qualData)) {
        if (outIDs && n < maxCount) outIDs[n] = kObjectID_Device;
        n++;
    }
    return n;
}

static UInt32 rt_collect_device_owned(
    AudioObjectPropertyScope scope,
    UInt32 qualSize,
    const void* qualData,
    AudioObjectID* outIDs,
    UInt32 maxCount
) {
    UInt32 n = 0;
    bool wantInput = (scope == kAudioObjectPropertyScopeGlobal || scope == kAudioObjectPropertyScopeInput);
    bool wantOutput = (scope == kAudioObjectPropertyScopeGlobal || scope == kAudioObjectPropertyScopeOutput);

    if (wantInput && rt_matches_class_qualifier(kAudioStreamClassID, kAudioObjectClassID, 0, qualSize, qualData)) {
        if (outIDs && n < maxCount) outIDs[n] = kObjectID_Stream_Input;
        n++;
    }
    if (wantOutput && rt_matches_class_qualifier(kAudioStreamClassID, kAudioObjectClassID, 0, qualSize, qualData)) {
        if (outIDs && n < maxCount) outIDs[n] = kObjectID_Stream_Output;
        n++;
    }
    if (wantInput && rt_matches_class_qualifier(kAudioVolumeControlClassID, kAudioLevelControlClassID, kAudioControlClassID, qualSize, qualData)) {
        if (outIDs && n < maxCount) outIDs[n] = kObjectID_Volume_Input;
        n++;
    }
    if (wantInput && rt_matches_class_qualifier(kAudioMuteControlClassID, kAudioBooleanControlClassID, kAudioControlClassID, qualSize, qualData)) {
        if (outIDs && n < maxCount) outIDs[n] = kObjectID_Mute_Input;
        n++;
    }
    return n;
}

/* ========================================================================= */
/* COM Lifecycle                                                             */
/* ========================================================================= */

static HRESULT rt_QueryInterface(void* inDriver, REFIID inUUID, LPVOID* outInterface) {
    (void)inDriver;
    CFUUIDRef requested = CFUUIDCreateFromUUIDBytes(NULL, inUUID);
    if (!requested) return E_NOINTERFACE;

    HRESULT hr = E_NOINTERFACE;
    if (CFEqual(requested, IUnknownUUID) || CFEqual(requested, kAudioServerPlugInDriverInterfaceUUID)) {
        atomic_fetch_add(&gState.refCount, 1);
        *outInterface = &gState;
        hr = S_OK;
    }
    CFRelease(requested);
    return hr;
}

static ULONG rt_AddRef(void* inDriver) {
    (void)inDriver;
    return atomic_fetch_add(&gState.refCount, 1) + 1;
}

static ULONG rt_Release(void* inDriver) {
    (void)inDriver;
    UInt32 prev = atomic_fetch_sub(&gState.refCount, 1);
    return prev > 0 ? prev - 1 : 0;
}

/* ========================================================================= */
/* Initialization & Device Management                                        */
/* ========================================================================= */

static OSStatus rt_Initialize(AudioServerPlugInDriverRef inDriver, AudioServerPlugInHostRef inHost) {
    (void)inDriver;
    pthread_mutex_lock(&gState.stateMutex);
    gState.host = inHost;
    rt_update_ticks_per_frame();
    pthread_mutex_unlock(&gState.stateMutex);
    return kAudioHardwareNoError;
}

static OSStatus rt_CreateDevice(
    AudioServerPlugInDriverRef inDriver,
    CFDictionaryRef inDescription,
    const AudioServerPlugInClientInfo* inClientInfo,
    AudioObjectID* outDeviceObjectID
) {
    (void)inDriver; (void)inDescription; (void)inClientInfo; (void)outDeviceObjectID;
    return kAudioHardwareUnsupportedOperationError;
}

static OSStatus rt_DestroyDevice(AudioServerPlugInDriverRef inDriver, AudioObjectID inDeviceObjectID) {
    (void)inDriver; (void)inDeviceObjectID;
    return kAudioHardwareUnsupportedOperationError;
}

static OSStatus rt_AddDeviceClient(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    const AudioServerPlugInClientInfo* inClientInfo
) {
    (void)inDriver; (void)inDeviceObjectID; (void)inClientInfo;
    return kAudioHardwareNoError;
}

static OSStatus rt_RemoveDeviceClient(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    const AudioServerPlugInClientInfo* inClientInfo
) {
    (void)inDriver; (void)inDeviceObjectID; (void)inClientInfo;
    return kAudioHardwareNoError;
}

static OSStatus rt_PerformDeviceConfigurationChange(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt64 inChangeAction,
    void* inChangeInfo
) {
    (void)inDriver; (void)inChangeInfo;
    if (inDeviceObjectID != kObjectID_Device) return kAudioHardwareBadObjectError;

    pthread_mutex_lock(&gState.stateMutex);
    Float64 requested = (Float64)inChangeAction;
    if (rt_is_valid_sample_rate(requested)) {
        gState.sampleRate = requested;
        rt_update_ticks_per_frame();
        memset(gState.ringBuffer, 0, sizeof(gState.ringBuffer));
        atomic_store_explicit(&gState.lastWriteSampleTime, 0, memory_order_release);
        gState.timestampSeed += 1;
    }
    pthread_mutex_unlock(&gState.stateMutex);
    return kAudioHardwareNoError;
}

static OSStatus rt_AbortDeviceConfigurationChange(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt64 inChangeAction,
    void* inChangeInfo
) {
    (void)inDriver; (void)inDeviceObjectID; (void)inChangeAction; (void)inChangeInfo;
    return kAudioHardwareNoError;
}

/* ========================================================================= */
/* Properties: PlugIn                                                        */
/* ========================================================================= */

static Boolean rt_PlugIn_HasProperty(const AudioObjectPropertyAddress* addr) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioObjectPropertyManufacturer:
        case kAudioObjectPropertyOwnedObjects:
        case kAudioPlugInPropertyBoxList:
        case kAudioPlugInPropertyTranslateUIDToBox:
        case kAudioPlugInPropertyDeviceList:
        case kAudioPlugInPropertyTranslateUIDToDevice:
        case kAudioPlugInPropertyResourceBundle:
            return true;
        default:
            return false;
    }
}

static OSStatus rt_PlugIn_GetPropertyDataSize(
    const AudioObjectPropertyAddress* addr,
    UInt32 qualSize,
    const void* qualData,
    UInt32* outSize
) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioPlugInPropertyBoxList:
        case kAudioPlugInPropertyTranslateUIDToBox:
        case kAudioPlugInPropertyDeviceList:
        case kAudioPlugInPropertyTranslateUIDToDevice:
            *outSize = sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyOwnedObjects: {
            UInt32 count = rt_collect_plugin_owned(qualSize, qualData, NULL, 0);
            *outSize = count * (UInt32)sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        }
        case kAudioObjectPropertyManufacturer:
        case kAudioPlugInPropertyResourceBundle:
            *outSize = sizeof(CFStringRef);
            return kAudioHardwareNoError;
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus rt_PlugIn_GetPropertyData(
    const AudioObjectPropertyAddress* addr,
    UInt32 qualSize,
    const void* qualData,
    UInt32 inSize,
    UInt32* outSize,
    void* outData
) {
    OSStatus err = kAudioHardwareUnknownPropertyError;
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
            rt_write_u32(kAudioObjectClassID, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyClass:
            rt_write_u32(kAudioPlugInClassID, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyOwner:
            rt_write_u32(kAudioObjectUnknown, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyManufacturer:
            rt_write_cfstring(kDeviceManufacturer, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyOwnedObjects: {
            UInt32 maxItems = inSize / (UInt32)sizeof(AudioObjectID);
            UInt32 written = rt_collect_plugin_owned(qualSize, qualData, (AudioObjectID*)outData, maxItems);
            *outSize = written * (UInt32)sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        }
        case kAudioPlugInPropertyBoxList:
            rt_write_u32(kObjectID_Box, inSize, outSize, outData, &err);
            return err;
        case kAudioPlugInPropertyTranslateUIDToBox: {
            if (qualSize < sizeof(CFStringRef) || qualData == NULL) {
                return kAudioHardwareBadPropertySizeError;
            }
            CFStringRef uid = *((const CFStringRef*)qualData);
            AudioObjectID matched = kAudioObjectUnknown;
            if (uid && CFStringCompare(uid, kBoxUID, 0) == kCFCompareEqualTo) {
                matched = kObjectID_Box;
            }
            rt_write_u32(matched, inSize, outSize, outData, &err);
            return err;
        }
        case kAudioPlugInPropertyDeviceList:
            rt_write_u32(kObjectID_Device, inSize, outSize, outData, &err);
            return err;
        case kAudioPlugInPropertyTranslateUIDToDevice: {
            if (qualSize < sizeof(CFStringRef) || qualData == NULL) {
                return kAudioHardwareBadPropertySizeError;
            }
            CFStringRef uid = *((const CFStringRef*)qualData);
            AudioObjectID matched = kAudioObjectUnknown;
            if (uid && CFStringCompare(uid, kDeviceUID, 0) == kCFCompareEqualTo) {
                matched = kObjectID_Device;
            }
            rt_write_u32(matched, inSize, outSize, outData, &err);
            return err;
        }
        case kAudioPlugInPropertyResourceBundle:
            rt_write_cfstring(CFSTR(""), inSize, outSize, outData, &err);
            return err;
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

/* ========================================================================= */
/* Properties: Box (Required for reliable macOS 14+ enumeration)             */
/* ========================================================================= */

static Boolean rt_Box_HasProperty(const AudioObjectPropertyAddress* addr) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioObjectPropertyName:
        case kAudioObjectPropertyManufacturer:
        case kAudioObjectPropertyOwnedObjects:
        case kAudioBoxPropertyBoxUID:
        case kAudioBoxPropertyTransportType:
        case kAudioBoxPropertyHasAudio:
        case kAudioBoxPropertyHasVideo:
        case kAudioBoxPropertyHasMIDI:
        case kAudioBoxPropertyIsProtected:
        case kAudioBoxPropertyAcquired:
        case kAudioBoxPropertyAcquisitionFailed:
        case kAudioBoxPropertyDeviceList:
        case kAudioBoxPropertyClockDeviceList:
            return true;
        default:
            return false;
    }
}

static OSStatus rt_Box_GetPropertyDataSize(const AudioObjectPropertyAddress* addr, UInt32* outSize) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioBoxPropertyTransportType:
        case kAudioBoxPropertyHasAudio:
        case kAudioBoxPropertyHasVideo:
        case kAudioBoxPropertyHasMIDI:
        case kAudioBoxPropertyIsProtected:
        case kAudioBoxPropertyAcquired:
        case kAudioBoxPropertyAcquisitionFailed:
        case kAudioBoxPropertyDeviceList:
            *outSize = sizeof(UInt32);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyName:
        case kAudioObjectPropertyManufacturer:
        case kAudioBoxPropertyBoxUID:
            *outSize = sizeof(CFStringRef);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyOwnedObjects:
        case kAudioBoxPropertyClockDeviceList:
            *outSize = 0;
            return kAudioHardwareNoError;
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus rt_Box_GetPropertyData(
    const AudioObjectPropertyAddress* addr,
    UInt32 inSize,
    UInt32* outSize,
    void* outData
) {
    OSStatus err = kAudioHardwareUnknownPropertyError;
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
            rt_write_u32(kAudioObjectClassID, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyClass:
            rt_write_u32(kAudioBoxClassID, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyOwner:
            rt_write_u32(kObjectID_PlugIn, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyName:
            rt_write_cfstring(kDeviceName, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyManufacturer:
            rt_write_cfstring(kDeviceManufacturer, inSize, outSize, outData, &err);
            return err;
        case kAudioBoxPropertyBoxUID:
            rt_write_cfstring(kBoxUID, inSize, outSize, outData, &err);
            return err;
        case kAudioBoxPropertyTransportType:
            rt_write_u32(kAudioDeviceTransportTypeUSB, inSize, outSize, outData, &err);
            return err;
        case kAudioBoxPropertyHasAudio:
            rt_write_u32(1, inSize, outSize, outData, &err);
            return err;
        case kAudioBoxPropertyHasVideo:
        case kAudioBoxPropertyHasMIDI:
        case kAudioBoxPropertyIsProtected:
        case kAudioBoxPropertyAcquisitionFailed:
            rt_write_u32(0, inSize, outSize, outData, &err);
            return err;
        case kAudioBoxPropertyAcquired: {
            pthread_mutex_lock(&gState.stateMutex);
            UInt32 acq = gState.boxAcquired ? 1 : 0;
            pthread_mutex_unlock(&gState.stateMutex);
            rt_write_u32(acq, inSize, outSize, outData, &err);
            return err;
        }
        case kAudioBoxPropertyDeviceList:
            rt_write_u32(kObjectID_Device, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyOwnedObjects:
        case kAudioBoxPropertyClockDeviceList:
            *outSize = 0;
            return kAudioHardwareNoError;
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

/* ========================================================================= */
/* Properties: Device                                                        */
/* ========================================================================= */

static Boolean rt_Device_HasProperty(const AudioObjectPropertyAddress* addr) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioObjectPropertyName:
        case kAudioObjectPropertyManufacturer:
        case kAudioObjectPropertyOwnedObjects:
        case kAudioDevicePropertyDeviceUID:
        case kAudioDevicePropertyModelUID:
        case kAudioDevicePropertyTransportType:
        case kAudioDevicePropertyRelatedDevices:
        case kAudioDevicePropertyClockDomain:
        case kAudioDevicePropertyDeviceIsAlive:
        case kAudioDevicePropertyDeviceIsRunning:
        case kAudioDevicePropertyDeviceCanBeDefaultDevice:
        case kAudioDevicePropertyDeviceCanBeDefaultSystemDevice:
        case kAudioDevicePropertyLatency:
        case kAudioDevicePropertyStreams:
        case kAudioObjectPropertyControlList:
        case kAudioDevicePropertySafetyOffset:
        case kAudioDevicePropertyNominalSampleRate:
        case kAudioDevicePropertyAvailableNominalSampleRates:
        case kAudioDevicePropertyIsHidden:
        case kAudioDevicePropertyZeroTimeStampPeriod:
        case kAudioDevicePropertyClockAlgorithm:
        case kAudioDevicePropertyClockIsStable:
        case kAudioDevicePropertyPreferredChannelsForStereo:
        case kAudioDevicePropertyPreferredChannelLayout:
            return true;
        default:
            return false;
    }
}

static OSStatus rt_Device_GetPropertyDataSize(
    const AudioObjectPropertyAddress* addr,
    UInt32 qualSize,
    const void* qualData,
    UInt32* outSize
) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioDevicePropertyTransportType:
        case kAudioDevicePropertyRelatedDevices:
        case kAudioDevicePropertyClockDomain:
        case kAudioDevicePropertyDeviceIsAlive:
        case kAudioDevicePropertyDeviceIsRunning:
        case kAudioDevicePropertyDeviceCanBeDefaultDevice:
        case kAudioDevicePropertyDeviceCanBeDefaultSystemDevice:
        case kAudioDevicePropertyLatency:
        case kAudioDevicePropertySafetyOffset:
        case kAudioDevicePropertyIsHidden:
        case kAudioDevicePropertyZeroTimeStampPeriod:
        case kAudioDevicePropertyClockAlgorithm:
        case kAudioDevicePropertyClockIsStable:
            *outSize = sizeof(UInt32);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyName:
        case kAudioObjectPropertyManufacturer:
        case kAudioDevicePropertyDeviceUID:
        case kAudioDevicePropertyModelUID:
            *outSize = sizeof(CFStringRef);
            return kAudioHardwareNoError;
        case kAudioDevicePropertyNominalSampleRate:
            *outSize = sizeof(Float64);
            return kAudioHardwareNoError;
        case kAudioDevicePropertyAvailableNominalSampleRates:
            *outSize = kNumSupportedSampleRates * (UInt32)sizeof(AudioValueRange);
            return kAudioHardwareNoError;
        case kAudioDevicePropertyPreferredChannelsForStereo:
            *outSize = 2 * sizeof(UInt32);
            return kAudioHardwareNoError;
        case kAudioDevicePropertyPreferredChannelLayout:
            *outSize = (UInt32)(offsetof(AudioChannelLayout, mChannelDescriptions) + kNumChannels * sizeof(AudioChannelDescription));
            return kAudioHardwareNoError;
        case kAudioDevicePropertyStreams:
            if (addr->mScope == kAudioObjectPropertyScopeInput || addr->mScope == kAudioObjectPropertyScopeOutput) {
                *outSize = sizeof(AudioObjectID);
            } else {
                *outSize = 2 * sizeof(AudioObjectID);
            }
            return kAudioHardwareNoError;
        case kAudioObjectPropertyControlList:
            if (addr->mScope == kAudioObjectPropertyScopeOutput) {
                *outSize = 0;
            } else {
                *outSize = 2 * sizeof(AudioObjectID);
            }
            return kAudioHardwareNoError;
        case kAudioObjectPropertyOwnedObjects: {
            UInt32 count = rt_collect_device_owned(addr->mScope, qualSize, qualData, NULL, 0);
            *outSize = count * (UInt32)sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        }
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus rt_Device_GetPropertyData(
    const AudioObjectPropertyAddress* addr,
    UInt32 qualSize,
    const void* qualData,
    UInt32 inSize,
    UInt32* outSize,
    void* outData
) {
    OSStatus err = kAudioHardwareUnknownPropertyError;
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
            rt_write_u32(kAudioObjectClassID, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyClass:
            rt_write_u32(kAudioDeviceClassID, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyOwner:
            rt_write_u32(kObjectID_PlugIn, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyName:
            rt_write_cfstring(kDeviceName, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyManufacturer:
            rt_write_cfstring(kDeviceManufacturer, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyDeviceUID:
            rt_write_cfstring(kDeviceUID, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyModelUID:
            rt_write_cfstring(kDeviceModelUID, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyTransportType:
            rt_write_u32(kAudioDeviceTransportTypeUSB, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyRelatedDevices:
            rt_write_u32(kObjectID_Device, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyClockDomain:
            rt_write_u32(0, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyClockAlgorithm:
            rt_write_u32(kAudioDeviceClockAlgorithmSimpleIIR, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyClockIsStable:
            rt_write_u32(1, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyDeviceIsAlive:
            rt_write_u32(1, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyDeviceIsRunning: {
            pthread_mutex_lock(&gState.stateMutex);
            UInt32 running = gState.ioClientCount > 0 ? 1 : 0;
            pthread_mutex_unlock(&gState.stateMutex);
            rt_write_u32(running, inSize, outSize, outData, &err);
            return err;
        }
        case kAudioDevicePropertyDeviceCanBeDefaultDevice:
            if (addr->mScope == kAudioObjectPropertyScopeInput) {
                rt_write_u32(1, inSize, outSize, outData, &err);
            } else {
                rt_write_u32(0, inSize, outSize, outData, &err);
            }
            return err;
        case kAudioDevicePropertyDeviceCanBeDefaultSystemDevice:
            rt_write_u32(0, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyLatency:
            rt_write_u32(0, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertySafetyOffset:
            rt_write_u32(64, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyIsHidden:
            rt_write_u32(0, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyZeroTimeStampPeriod:
            rt_write_u32(kClockPeriodFrames, inSize, outSize, outData, &err);
            return err;
        case kAudioDevicePropertyNominalSampleRate: {
            pthread_mutex_lock(&gState.stateMutex);
            Float64 rate = gState.sampleRate;
            pthread_mutex_unlock(&gState.stateMutex);
            rt_write_f64(rate, inSize, outSize, outData, &err);
            return err;
        }
        case kAudioDevicePropertyAvailableNominalSampleRates: {
            UInt32 needed = kNumSupportedSampleRates * (UInt32)sizeof(AudioValueRange);
            if (inSize < needed) return kAudioHardwareBadPropertySizeError;
            AudioValueRange* ranges = (AudioValueRange*)outData;
            for (UInt32 i = 0; i < kNumSupportedSampleRates; ++i) {
                ranges[i].mMinimum = kSupportedSampleRates[i];
                ranges[i].mMaximum = kSupportedSampleRates[i];
            }
            *outSize = needed;
            return kAudioHardwareNoError;
        }
        case kAudioDevicePropertyPreferredChannelsForStereo: {
            UInt32 needed = 2 * sizeof(UInt32);
            if (inSize < needed) return kAudioHardwareBadPropertySizeError;
            UInt32* ch = (UInt32*)outData;
            ch[0] = 1;
            ch[1] = 2;
            *outSize = needed;
            return kAudioHardwareNoError;
        }
        case kAudioDevicePropertyPreferredChannelLayout: {
            UInt32 needed = (UInt32)(offsetof(AudioChannelLayout, mChannelDescriptions) + kNumChannels * sizeof(AudioChannelDescription));
            if (inSize < needed) return kAudioHardwareBadPropertySizeError;
            AudioChannelLayout* layout = (AudioChannelLayout*)outData;
            memset(layout, 0, needed);
            layout->mChannelLayoutTag = kAudioChannelLayoutTag_UseChannelDescriptions;
            layout->mNumberChannelDescriptions = kNumChannels;
            layout->mChannelDescriptions[0].mChannelLabel = kAudioChannelLabel_Left;
            layout->mChannelDescriptions[1].mChannelLabel = kAudioChannelLabel_Right;
            *outSize = needed;
            return kAudioHardwareNoError;
        }
        case kAudioDevicePropertyStreams: {
            if (addr->mScope == kAudioObjectPropertyScopeInput) {
                rt_write_u32(kObjectID_Stream_Input, inSize, outSize, outData, &err);
                return err;
            }
            if (addr->mScope == kAudioObjectPropertyScopeOutput) {
                rt_write_u32(kObjectID_Stream_Output, inSize, outSize, outData, &err);
                return err;
            }
            UInt32 needed = 2 * sizeof(AudioObjectID);
            if (inSize < needed) return kAudioHardwareBadPropertySizeError;
            AudioObjectID* list = (AudioObjectID*)outData;
            list[0] = kObjectID_Stream_Input;
            list[1] = kObjectID_Stream_Output;
            *outSize = needed;
            return kAudioHardwareNoError;
        }
        case kAudioObjectPropertyControlList: {
            if (addr->mScope == kAudioObjectPropertyScopeOutput) {
                *outSize = 0;
                return kAudioHardwareNoError;
            }
            UInt32 needed = 2 * sizeof(AudioObjectID);
            if (inSize < needed) return kAudioHardwareBadPropertySizeError;
            AudioObjectID* list = (AudioObjectID*)outData;
            list[0] = kObjectID_Volume_Input;
            list[1] = kObjectID_Mute_Input;
            *outSize = needed;
            return kAudioHardwareNoError;
        }
        case kAudioObjectPropertyOwnedObjects: {
            UInt32 maxItems = inSize / (UInt32)sizeof(AudioObjectID);
            UInt32 written = rt_collect_device_owned(addr->mScope, qualSize, qualData, (AudioObjectID*)outData, maxItems);
            *outSize = written * (UInt32)sizeof(AudioObjectID);
            return kAudioHardwareNoError;
        }
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

/* ========================================================================= */
/* Properties: Streams                                                       */
/* ========================================================================= */

static Boolean rt_Stream_HasProperty(const AudioObjectPropertyAddress* addr) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioObjectPropertyName:
        case kAudioStreamPropertyIsActive:
        case kAudioStreamPropertyDirection:
        case kAudioStreamPropertyTerminalType:
        case kAudioStreamPropertyStartingChannel:
        case kAudioStreamPropertyLatency:
        case kAudioStreamPropertyVirtualFormat:
        case kAudioStreamPropertyPhysicalFormat:
        case kAudioStreamPropertyAvailableVirtualFormats:
        case kAudioStreamPropertyAvailablePhysicalFormats:
            return true;
        default:
            return false;
    }
}

static OSStatus rt_Stream_GetPropertyDataSize(const AudioObjectPropertyAddress* addr, UInt32* outSize) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioStreamPropertyIsActive:
        case kAudioStreamPropertyDirection:
        case kAudioStreamPropertyTerminalType:
        case kAudioStreamPropertyStartingChannel:
        case kAudioStreamPropertyLatency:
            *outSize = sizeof(UInt32);
            return kAudioHardwareNoError;
        case kAudioObjectPropertyName:
            *outSize = sizeof(CFStringRef);
            return kAudioHardwareNoError;
        case kAudioStreamPropertyVirtualFormat:
        case kAudioStreamPropertyPhysicalFormat:
            *outSize = sizeof(AudioStreamBasicDescription);
            return kAudioHardwareNoError;
        case kAudioStreamPropertyAvailableVirtualFormats:
        case kAudioStreamPropertyAvailablePhysicalFormats:
            *outSize = kNumSupportedSampleRates * (UInt32)sizeof(AudioStreamRangedDescription);
            return kAudioHardwareNoError;
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

static OSStatus rt_Stream_GetPropertyData(
    AudioObjectID obj,
    const AudioObjectPropertyAddress* addr,
    UInt32 inSize,
    UInt32* outSize,
    void* outData
) {
    bool isInput = (obj == kObjectID_Stream_Input);
    OSStatus err = kAudioHardwareUnknownPropertyError;
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
            rt_write_u32(kAudioObjectClassID, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyClass:
            rt_write_u32(kAudioStreamClassID, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyOwner:
            rt_write_u32(kObjectID_Device, inSize, outSize, outData, &err);
            return err;
        case kAudioObjectPropertyName:
            rt_write_cfstring(isInput ? kInputStreamName : kOutputStreamName, inSize, outSize, outData, &err);
            return err;
        case kAudioStreamPropertyIsActive: {
            pthread_mutex_lock(&gState.stateMutex);
            UInt32 active = (isInput ? gState.streamActiveInput : gState.streamActiveOutput) ? 1 : 0;
            pthread_mutex_unlock(&gState.stateMutex);
            rt_write_u32(active, inSize, outSize, outData, &err);
            return err;
        }
        case kAudioStreamPropertyDirection:
            rt_write_u32(isInput ? 1 : 0, inSize, outSize, outData, &err);
            return err;
        case kAudioStreamPropertyTerminalType:
            rt_write_u32(isInput ? kAudioStreamTerminalTypeMicrophone : kAudioStreamTerminalTypeSpeaker, inSize, outSize, outData, &err);
            return err;
        case kAudioStreamPropertyStartingChannel:
            rt_write_u32(1, inSize, outSize, outData, &err);
            return err;
        case kAudioStreamPropertyLatency:
            rt_write_u32(0, inSize, outSize, outData, &err);
            return err;
        case kAudioStreamPropertyVirtualFormat:
        case kAudioStreamPropertyPhysicalFormat: {
            if (inSize < sizeof(AudioStreamBasicDescription)) return kAudioHardwareBadPropertySizeError;
            pthread_mutex_lock(&gState.stateMutex);
            Float64 rate = gState.sampleRate;
            pthread_mutex_unlock(&gState.stateMutex);
            *((AudioStreamBasicDescription*)outData) = rt_make_asbd(rate);
            *outSize = sizeof(AudioStreamBasicDescription);
            return kAudioHardwareNoError;
        }
        case kAudioStreamPropertyAvailableVirtualFormats:
        case kAudioStreamPropertyAvailablePhysicalFormats: {
            UInt32 needed = kNumSupportedSampleRates * (UInt32)sizeof(AudioStreamRangedDescription);
            if (inSize < needed) return kAudioHardwareBadPropertySizeError;
            AudioStreamRangedDescription* descs = (AudioStreamRangedDescription*)outData;
            for (UInt32 i = 0; i < kNumSupportedSampleRates; ++i) {
                descs[i].mFormat = rt_make_asbd(kSupportedSampleRates[i]);
                descs[i].mSampleRateRange.mMinimum = kSupportedSampleRates[i];
                descs[i].mSampleRateRange.mMaximum = kSupportedSampleRates[i];
            }
            *outSize = needed;
            return kAudioHardwareNoError;
        }
        default:
            return kAudioHardwareUnknownPropertyError;
    }
}

/* ========================================================================= */
/* Properties: Volume & Mute Controls                                        */
/* ========================================================================= */

static Boolean rt_Volume_HasProperty(const AudioObjectPropertyAddress* addr) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioControlPropertyScope:
        case kAudioControlPropertyElement:
        case kAudioLevelControlPropertyScalarValue:
        case kAudioLevelControlPropertyDecibelValue:
        case kAudioLevelControlPropertyDecibelRange:
        case kAudioLevelControlPropertyConvertScalarToDecibels:
        case kAudioLevelControlPropertyConvertDecibelsToScalar:
            return true;
        default:
            return false;
    }
}

static Boolean rt_Mute_HasProperty(const AudioObjectPropertyAddress* addr) {
    switch (addr->mSelector) {
        case kAudioObjectPropertyBaseClass:
        case kAudioObjectPropertyClass:
        case kAudioObjectPropertyOwner:
        case kAudioControlPropertyScope:
        case kAudioControlPropertyElement:
        case kAudioBooleanControlPropertyValue:
            return true;
        default:
            return false;
    }
}

/* ========================================================================= */
/* Generic Property Dispatch                                                 */
/* ========================================================================= */

static Boolean rt_HasProperty(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress
) {
    (void)inDriver; (void)inClientProcessID;
    switch (inObjectID) {
        case kObjectID_PlugIn:       return rt_PlugIn_HasProperty(inAddress);
        case kObjectID_Box:          return rt_Box_HasProperty(inAddress);
        case kObjectID_Device:       return rt_Device_HasProperty(inAddress);
        case kObjectID_Stream_Input:
        case kObjectID_Stream_Output:return rt_Stream_HasProperty(inAddress);
        case kObjectID_Volume_Input: return rt_Volume_HasProperty(inAddress);
        case kObjectID_Mute_Input:   return rt_Mute_HasProperty(inAddress);
        default:                     return false;
    }
}

static OSStatus rt_IsPropertySettable(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress,
    Boolean* outIsSettable
) {
    (void)inDriver; (void)inClientProcessID;
    *outIsSettable = false;
    if (inObjectID == kObjectID_Box && inAddress->mSelector == kAudioBoxPropertyAcquired) {
        *outIsSettable = true;
    } else if (inObjectID == kObjectID_Device && inAddress->mSelector == kAudioDevicePropertyNominalSampleRate) {
        *outIsSettable = true;
    } else if ((inObjectID == kObjectID_Stream_Input || inObjectID == kObjectID_Stream_Output) &&
               (inAddress->mSelector == kAudioStreamPropertyIsActive ||
                inAddress->mSelector == kAudioStreamPropertyVirtualFormat ||
                inAddress->mSelector == kAudioStreamPropertyPhysicalFormat)) {
        *outIsSettable = true;
    } else if (inObjectID == kObjectID_Volume_Input &&
               (inAddress->mSelector == kAudioLevelControlPropertyScalarValue ||
                inAddress->mSelector == kAudioLevelControlPropertyDecibelValue)) {
        *outIsSettable = true;
    } else if (inObjectID == kObjectID_Mute_Input &&
               inAddress->mSelector == kAudioBooleanControlPropertyValue) {
        *outIsSettable = true;
    }
    return kAudioHardwareNoError;
}

static OSStatus rt_GetPropertyDataSize(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inQualifierDataSize,
    const void* inQualifierData,
    UInt32* outDataSize
) {
    (void)inDriver; (void)inClientProcessID;
    switch (inObjectID) {
        case kObjectID_PlugIn:
            return rt_PlugIn_GetPropertyDataSize(inAddress, inQualifierDataSize, inQualifierData, outDataSize);
        case kObjectID_Box:
            return rt_Box_GetPropertyDataSize(inAddress, outDataSize);
        case kObjectID_Device:
            return rt_Device_GetPropertyDataSize(inAddress, inQualifierDataSize, inQualifierData, outDataSize);
        case kObjectID_Stream_Input:
        case kObjectID_Stream_Output:
            return rt_Stream_GetPropertyDataSize(inAddress, outDataSize);
        case kObjectID_Volume_Input:
            if (inAddress->mSelector == kAudioLevelControlPropertyDecibelRange) {
                *outDataSize = sizeof(AudioValueRange);
            } else if (inAddress->mSelector == kAudioLevelControlPropertyScalarValue ||
                       inAddress->mSelector == kAudioLevelControlPropertyDecibelValue ||
                       inAddress->mSelector == kAudioLevelControlPropertyConvertScalarToDecibels ||
                       inAddress->mSelector == kAudioLevelControlPropertyConvertDecibelsToScalar) {
                *outDataSize = sizeof(Float32);
            } else {
                *outDataSize = sizeof(UInt32);
            }
            return kAudioHardwareNoError;
        case kObjectID_Mute_Input:
            *outDataSize = sizeof(UInt32);
            return kAudioHardwareNoError;
        default:
            return kAudioHardwareBadObjectError;
    }
}

static OSStatus rt_GetPropertyData(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inQualifierDataSize,
    const void* inQualifierData,
    UInt32 inDataSize,
    UInt32* outDataSize,
    void* outData
) {
    (void)inDriver; (void)inClientProcessID;
    OSStatus err = kAudioHardwareUnknownPropertyError;
    switch (inObjectID) {
        case kObjectID_PlugIn:
            return rt_PlugIn_GetPropertyData(inAddress, inQualifierDataSize, inQualifierData, inDataSize, outDataSize, outData);
        case kObjectID_Box:
            return rt_Box_GetPropertyData(inAddress, inDataSize, outDataSize, outData);
        case kObjectID_Device:
            return rt_Device_GetPropertyData(inAddress, inQualifierDataSize, inQualifierData, inDataSize, outDataSize, outData);
        case kObjectID_Stream_Input:
        case kObjectID_Stream_Output:
            return rt_Stream_GetPropertyData(inObjectID, inAddress, inDataSize, outDataSize, outData);
        case kObjectID_Volume_Input:
            switch (inAddress->mSelector) {
                case kAudioObjectPropertyBaseClass:
                    rt_write_u32(kAudioLevelControlClassID, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioObjectPropertyClass:
                    rt_write_u32(kAudioVolumeControlClassID, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioObjectPropertyOwner:
                    rt_write_u32(kObjectID_Device, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioControlPropertyScope:
                    rt_write_u32(kAudioObjectPropertyScopeInput, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioControlPropertyElement:
                    rt_write_u32(kAudioObjectPropertyElementMain, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioLevelControlPropertyScalarValue: {
                    pthread_mutex_lock(&gState.stateMutex);
                    Float32 val = gState.inputVolumeScalar;
                    pthread_mutex_unlock(&gState.stateMutex);
                    rt_write_f32(val, inDataSize, outDataSize, outData, &err);
                    return err;
                }
                case kAudioLevelControlPropertyDecibelValue: {
                    pthread_mutex_lock(&gState.stateMutex);
                    Float32 val = rt_scalar_to_db(gState.inputVolumeScalar);
                    pthread_mutex_unlock(&gState.stateMutex);
                    rt_write_f32(val, inDataSize, outDataSize, outData, &err);
                    return err;
                }
                case kAudioLevelControlPropertyDecibelRange: {
                    if (inDataSize < sizeof(AudioValueRange)) return kAudioHardwareBadPropertySizeError;
                    AudioValueRange* r = (AudioValueRange*)outData;
                    r->mMinimum = -96.0;
                    r->mMaximum = 0.0;
                    *outDataSize = sizeof(AudioValueRange);
                    return kAudioHardwareNoError;
                }
                case kAudioLevelControlPropertyConvertScalarToDecibels: {
                    if (inDataSize < sizeof(Float32)) return kAudioHardwareBadPropertySizeError;
                    Float32 s = *((Float32*)outData);
                    rt_write_f32(rt_scalar_to_db(s), inDataSize, outDataSize, outData, &err);
                    return err;
                }
                case kAudioLevelControlPropertyConvertDecibelsToScalar: {
                    if (inDataSize < sizeof(Float32)) return kAudioHardwareBadPropertySizeError;
                    Float32 db = *((Float32*)outData);
                    rt_write_f32(rt_db_to_scalar(db), inDataSize, outDataSize, outData, &err);
                    return err;
                }
                default:
                    return kAudioHardwareUnknownPropertyError;
            }
        case kObjectID_Mute_Input:
            switch (inAddress->mSelector) {
                case kAudioObjectPropertyBaseClass:
                    rt_write_u32(kAudioBooleanControlClassID, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioObjectPropertyClass:
                    rt_write_u32(kAudioMuteControlClassID, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioObjectPropertyOwner:
                    rt_write_u32(kObjectID_Device, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioControlPropertyScope:
                    rt_write_u32(kAudioObjectPropertyScopeInput, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioControlPropertyElement:
                    rt_write_u32(kAudioObjectPropertyElementMain, inDataSize, outDataSize, outData, &err);
                    return err;
                case kAudioBooleanControlPropertyValue: {
                    pthread_mutex_lock(&gState.stateMutex);
                    UInt32 muted = gState.inputMuted ? 1 : 0;
                    pthread_mutex_unlock(&gState.stateMutex);
                    rt_write_u32(muted, inDataSize, outDataSize, outData, &err);
                    return err;
                }
                default:
                    return kAudioHardwareUnknownPropertyError;
            }
        default:
            return kAudioHardwareBadObjectError;
    }
}

static OSStatus rt_SetPropertyData(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inObjectID,
    pid_t inClientProcessID,
    const AudioObjectPropertyAddress* inAddress,
    UInt32 inQualifierDataSize,
    const void* inQualifierData,
    UInt32 inDataSize,
    const void* inData
) {
    (void)inDriver; (void)inClientProcessID; (void)inQualifierDataSize; (void)inQualifierData;
    if (inObjectID == kObjectID_Box && inAddress->mSelector == kAudioBoxPropertyAcquired) {
        if (inDataSize < sizeof(UInt32)) return kAudioHardwareBadPropertySizeError;
        bool acq = (*((const UInt32*)inData)) != 0;
        pthread_mutex_lock(&gState.stateMutex);
        gState.boxAcquired = acq;
        pthread_mutex_unlock(&gState.stateMutex);
        return kAudioHardwareNoError;
    }

    if (inObjectID == kObjectID_Device && inAddress->mSelector == kAudioDevicePropertyNominalSampleRate) {
        if (inDataSize < sizeof(Float64)) return kAudioHardwareBadPropertySizeError;
        Float64 newRate = *((const Float64*)inData);
        if (!rt_is_valid_sample_rate(newRate)) return kAudioDeviceUnsupportedFormatError;

        AudioServerPlugInHostRef host = NULL;
        bool changed = false;
        pthread_mutex_lock(&gState.stateMutex);
        if (newRate != gState.sampleRate) {
            host = gState.host;
            changed = true;
        }
        pthread_mutex_unlock(&gState.stateMutex);

        if (changed && host != NULL) {
            host->RequestDeviceConfigurationChange(host, kObjectID_Device, (UInt64)newRate, NULL);
        }
        return kAudioHardwareNoError;
    }

    if ((inObjectID == kObjectID_Stream_Input || inObjectID == kObjectID_Stream_Output)) {
        if (inAddress->mSelector == kAudioStreamPropertyIsActive) {
            if (inDataSize < sizeof(UInt32)) return kAudioHardwareBadPropertySizeError;
            bool active = (*((const UInt32*)inData)) != 0;
            pthread_mutex_lock(&gState.stateMutex);
            if (inObjectID == kObjectID_Stream_Input) gState.streamActiveInput = active;
            else gState.streamActiveOutput = active;
            pthread_mutex_unlock(&gState.stateMutex);
            return kAudioHardwareNoError;
        }
        if (inAddress->mSelector == kAudioStreamPropertyVirtualFormat ||
            inAddress->mSelector == kAudioStreamPropertyPhysicalFormat) {
            if (inDataSize < sizeof(AudioStreamBasicDescription)) return kAudioHardwareBadPropertySizeError;
            const AudioStreamBasicDescription* asbd = (const AudioStreamBasicDescription*)inData;
            if (!rt_is_valid_sample_rate(asbd->mSampleRate)) return kAudioDeviceUnsupportedFormatError;
            if (asbd->mChannelsPerFrame != kNumChannels) return kAudioDeviceUnsupportedFormatError;
            AudioServerPlugInHostRef host = NULL;
            bool changed = false;
            pthread_mutex_lock(&gState.stateMutex);
            if (asbd->mSampleRate != gState.sampleRate) {
                host = gState.host;
                changed = true;
            }
            pthread_mutex_unlock(&gState.stateMutex);
            if (changed && host != NULL) {
                host->RequestDeviceConfigurationChange(host, kObjectID_Device, (UInt64)asbd->mSampleRate, NULL);
            }
            return kAudioHardwareNoError;
        }
    }

    if (inObjectID == kObjectID_Volume_Input) {
        if (inDataSize < sizeof(Float32)) return kAudioHardwareBadPropertySizeError;
        Float32 val = *((const Float32*)inData);
        Float32 scalar = (inAddress->mSelector == kAudioLevelControlPropertyDecibelValue)
            ? rt_db_to_scalar(val)
            : (val < 0.0f ? 0.0f : (val > 1.0f ? 1.0f : val));
        pthread_mutex_lock(&gState.stateMutex);
        gState.inputVolumeScalar = scalar;
        pthread_mutex_unlock(&gState.stateMutex);
        return kAudioHardwareNoError;
    }

    if (inObjectID == kObjectID_Mute_Input && inAddress->mSelector == kAudioBooleanControlPropertyValue) {
        if (inDataSize < sizeof(UInt32)) return kAudioHardwareBadPropertySizeError;
        bool muted = (*((const UInt32*)inData)) != 0;
        pthread_mutex_lock(&gState.stateMutex);
        gState.inputMuted = muted;
        pthread_mutex_unlock(&gState.stateMutex);
        return kAudioHardwareNoError;
    }

    return kAudioHardwareUnknownPropertyError;
}

/* ========================================================================= */
/* Real-Time IO                                                              */
/* ========================================================================= */

static OSStatus rt_StartIO(AudioServerPlugInDriverRef inDriver, AudioObjectID inDeviceObjectID, UInt32 inClientID) {
    (void)inDriver; (void)inClientID;
    if (inDeviceObjectID != kObjectID_Device) return kAudioHardwareBadObjectError;
    pthread_mutex_lock(&gState.stateMutex);
    if (gState.ioClientCount == 0) {
        gState.anchorHostTime = mach_absolute_time();
        gState.anchorSampleTime = 0.0;
        gState.timestampSeed += 1;
        memset(gState.ringBuffer, 0, sizeof(gState.ringBuffer));
        atomic_store_explicit(&gState.lastWriteSampleTime, 0, memory_order_release);
        atomic_store_explicit(&gState.lastWriteHostTime, 0, memory_order_release);
    }
    gState.ioClientCount += 1;
    pthread_mutex_unlock(&gState.stateMutex);
    return kAudioHardwareNoError;
}

static OSStatus rt_StopIO(AudioServerPlugInDriverRef inDriver, AudioObjectID inDeviceObjectID, UInt32 inClientID) {
    (void)inDriver; (void)inClientID;
    if (inDeviceObjectID != kObjectID_Device) return kAudioHardwareBadObjectError;
    pthread_mutex_lock(&gState.stateMutex);
    if (gState.ioClientCount > 0) gState.ioClientCount -= 1;
    pthread_mutex_unlock(&gState.stateMutex);
    return kAudioHardwareNoError;
}

static OSStatus rt_GetZeroTimeStamp(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID,
    Float64* outSampleTime,
    UInt64* outHostTime,
    UInt64* outSeed
) {
    (void)inDriver; (void)inClientID;
    if (inDeviceObjectID != kObjectID_Device) return kAudioHardwareBadObjectError;

    UInt64 now = mach_absolute_time();
    Float64 ticksPerCycle = (Float64)kClockPeriodFrames * gState.hostTicksPerFrame;
    if (ticksPerCycle <= 0.0) ticksPerCycle = 1.0;

    Float64 elapsedTicks = (Float64)(now >= gState.anchorHostTime ? (now - gState.anchorHostTime) : 0);
    UInt64 cycle = (UInt64)(elapsedTicks / ticksPerCycle);

    *outSampleTime = (Float64)(cycle * (UInt64)kClockPeriodFrames);
    *outHostTime = gState.anchorHostTime + (UInt64)((Float64)cycle * ticksPerCycle);
    *outSeed = gState.timestampSeed;
    return kAudioHardwareNoError;
}

static OSStatus rt_WillDoIOOperation(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID,
    UInt32 inOperationID,
    Boolean* outWillDo,
    Boolean* outWillDoInPlace
) {
    (void)inDriver; (void)inDeviceObjectID; (void)inClientID;
    *outWillDo = false;
    *outWillDoInPlace = true;
    switch (inOperationID) {
        case kAudioServerPlugInIOOperationWriteMix:
        case kAudioServerPlugInIOOperationReadInput:
            *outWillDo = true;
            break;
        default:
            break;
    }
    return kAudioHardwareNoError;
}

static OSStatus rt_BeginIOOperation(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID,
    UInt32 inOperationID,
    UInt32 inIOBufferFrameSize,
    const AudioServerPlugInIOCycleInfo* inIOCycleInfo
) {
    (void)inDriver; (void)inDeviceObjectID; (void)inClientID;
    (void)inOperationID; (void)inIOBufferFrameSize; (void)inIOCycleInfo;
    return kAudioHardwareNoError;
}

static OSStatus rt_DoIOOperation(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    AudioObjectID inStreamObjectID,
    UInt32 inClientID,
    UInt32 inOperationID,
    UInt32 inIOBufferFrameSize,
    const AudioServerPlugInIOCycleInfo* inIOCycleInfo,
    void* ioMainBuffer,
    void* ioSecondaryBuffer
) {
    (void)inDriver; (void)inStreamObjectID; (void)inClientID; (void)ioSecondaryBuffer;
    if (inDeviceObjectID != kObjectID_Device || ioMainBuffer == NULL) {
        return kAudioHardwareNoError;
    }

    Float32* samples = (Float32*)ioMainBuffer;
    Float64 rawSampleTime = (inOperationID == kAudioServerPlugInIOOperationWriteMix
        ? inIOCycleInfo->mOutputTime.mSampleTime
        : inIOCycleInfo->mInputTime.mSampleTime);
    int64_t signedSampleTime = (int64_t)llround(rawSampleTime);
    UInt64 sampleTime = (UInt64)signedSampleTime;

    if (inOperationID == kAudioServerPlugInIOOperationWriteMix) {
        for (UInt32 f = 0; f < inIOBufferFrameSize; ++f) {
            UInt64 idx = ((sampleTime + f) & kRingBufferMask) * kNumChannels;
            gState.ringBuffer[idx]     = samples[f * kNumChannels];
            gState.ringBuffer[idx + 1] = samples[f * kNumChannels + 1];
        }
        atomic_store_explicit(&gState.lastWriteSampleTime, sampleTime + inIOBufferFrameSize, memory_order_release);
        atomic_store_explicit(&gState.lastWriteHostTime, mach_absolute_time(), memory_order_release);
    } else if (inOperationID == kAudioServerPlugInIOOperationReadInput) {
        UInt64 lastWriteTime = atomic_load_explicit(&gState.lastWriteHostTime, memory_order_acquire);
        UInt64 now = mach_absolute_time();
        bool stale = (lastWriteTime == 0);
        if (!stale && gState.hostTicksPerFrame > 0.0) {
            Float64 maxAgeTicks = gState.hostTicksPerFrame * gState.sampleRate * 0.5;
            if ((Float64)(now > lastWriteTime ? (now - lastWriteTime) : 0) > maxAgeTicks) {
                stale = true;
            }
        }

        Float32 gain = gState.inputMuted ? 0.0f : gState.inputVolumeScalar;
        if (stale || gain == 0.0f) {
            memset(samples, 0, inIOBufferFrameSize * kNumChannels * sizeof(Float32));
        } else {
            for (UInt32 f = 0; f < inIOBufferFrameSize; ++f) {
                UInt64 idx = ((sampleTime + f) & kRingBufferMask) * kNumChannels;
                samples[f * kNumChannels]     = gState.ringBuffer[idx] * gain;
                samples[f * kNumChannels + 1] = gState.ringBuffer[idx + 1] * gain;
            }
        }
    }

    return kAudioHardwareNoError;
}

static OSStatus rt_EndIOOperation(
    AudioServerPlugInDriverRef inDriver,
    AudioObjectID inDeviceObjectID,
    UInt32 inClientID,
    UInt32 inOperationID,
    UInt32 inIOBufferFrameSize,
    const AudioServerPlugInIOCycleInfo* inIOCycleInfo
) {
    (void)inDriver; (void)inDeviceObjectID; (void)inClientID;
    (void)inOperationID; (void)inIOBufferFrameSize; (void)inIOCycleInfo;
    return kAudioHardwareNoError;
}

/* ========================================================================= */
/* Driver Interface VTable & Factory                                         */
/* ========================================================================= */

static AudioServerPlugInDriverInterface gVTable = {
    NULL,
    rt_QueryInterface,
    rt_AddRef,
    rt_Release,
    rt_Initialize,
    rt_CreateDevice,
    rt_DestroyDevice,
    rt_AddDeviceClient,
    rt_RemoveDeviceClient,
    rt_PerformDeviceConfigurationChange,
    rt_AbortDeviceConfigurationChange,
    rt_HasProperty,
    rt_IsPropertySettable,
    rt_GetPropertyDataSize,
    rt_GetPropertyData,
    rt_SetPropertyData,
    rt_StartIO,
    rt_StopIO,
    rt_GetZeroTimeStamp,
    rt_WillDoIOOperation,
    rt_BeginIOOperation,
    rt_DoIOOperation,
    rt_EndIOOperation
};

__attribute__((visibility("default")))
void* RemoteTalkMic_Create(CFAllocatorRef inAllocator, CFUUIDRef inRequestedTypeUUID) {
    (void)inAllocator;
    if (!CFEqual(inRequestedTypeUUID, kAudioServerPlugInTypeUUID)) {
        return NULL;
    }

    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        memset(&gState, 0, sizeof(gState));
        gState.vtable = &gVTable;
        atomic_init(&gState.refCount, 1);
        pthread_mutex_init(&gState.stateMutex, NULL);
        gState.sampleRate = kDefaultSampleRate;
        gState.boxAcquired = true;
        gState.inputVolumeScalar = 1.0f;
        gState.inputMuted = false;
        gState.streamActiveInput = true;
        gState.streamActiveOutput = true;
        gState.timestampSeed = 1;
        mach_timebase_info(&gState.timebase);
        rt_update_ticks_per_frame();
        gDriverRef = &gState.vtable;
    });

    atomic_fetch_add(&gState.refCount, 1);
    return gDriverRef;
}
