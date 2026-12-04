//! Mirelia CoreAudio output backend: shared and exclusive (hog) mode.
//!
//! Both modes render through an AUHAL unit bound to one device and fed
//! interleaved f32 at the engine's stream format. Shared streams leave the
//! device's nominal rate alone and let AUHAL's converter adapt the stream to
//! it, as AUTOCONVERTPCM does on Windows. Exclusive streams take hog mode and
//! switch the device to the stream's rate before the unit is initialized, so
//! AUHAL passes the samples through unconverted (bit-perfect: no mixer, no
//! SRC). The previous rate and hog mode are restored when the stream closes.
//!
//! The HAL takes float even in hog mode and converts to the device's integer
//! format itself, so this backend has no integer conversion point and never
//! applies dither.
//!
//! Device ids are CoreAudio device UIDs, which stay stable across reboots and
//! reconnects, unlike `AudioObjectID`s.

#![cfg(target_os = "macos")]

use std::ffi::c_void;
use std::mem::MaybeUninit;
use std::ptr::{self, NonNull};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use block2::RcBlock;
use dispatch2::{DispatchQueue, DispatchRetained};
use objc2_audio_toolbox::{
    AURenderCallbackStruct, AudioComponentDescription, AudioComponentFindNext,
    AudioComponentInstanceDispose, AudioComponentInstanceNew, AudioOutputUnitStart,
    AudioOutputUnitStop, AudioUnit, AudioUnitGetProperty, AudioUnitInitialize,
    AudioUnitRenderActionFlags, AudioUnitSetProperty, AudioUnitUninitialize,
    kAudioOutputUnitProperty_CurrentDevice, kAudioUnitManufacturer_Apple,
    kAudioUnitProperty_MaximumFramesPerSlice, kAudioUnitProperty_SetRenderCallback,
    kAudioUnitProperty_StreamFormat, kAudioUnitScope_Global, kAudioUnitScope_Input,
    kAudioUnitSubType_HALOutput, kAudioUnitType_Output,
};
use objc2_core_audio::{
    AudioObjectAddPropertyListenerBlock, AudioObjectGetPropertyData,
    AudioObjectGetPropertyDataSize, AudioObjectID, AudioObjectPropertyAddress,
    AudioObjectPropertyScope, AudioObjectPropertySelector, AudioObjectRemovePropertyListenerBlock,
    AudioObjectSetPropertyData, kAudioDevicePermissionsError,
    kAudioDevicePropertyAvailableNominalSampleRates, kAudioDevicePropertyBufferFrameSize,
    kAudioDevicePropertyDeviceIsAlive, kAudioDevicePropertyDeviceUID, kAudioDevicePropertyHogMode,
    kAudioDevicePropertyLatency, kAudioDevicePropertyNominalSampleRate,
    kAudioDevicePropertySafetyOffset, kAudioDevicePropertyStreamConfiguration,
    kAudioDevicePropertyStreams, kAudioDeviceUnsupportedFormatError, kAudioHardwareBadDeviceError,
    kAudioHardwareBadObjectError, kAudioHardwarePropertyDefaultOutputDevice,
    kAudioHardwarePropertyDevices, kAudioHardwarePropertyTranslateUIDToDevice,
    kAudioObjectPropertyElementMain, kAudioObjectPropertyName, kAudioObjectPropertyScopeGlobal,
    kAudioObjectPropertyScopeOutput, kAudioObjectSystemObject, kAudioObjectUnknown,
    kAudioStreamPropertyLatency,
};
use objc2_core_audio_types::{
    AudioBuffer, AudioBufferList, AudioStreamBasicDescription, AudioTimeStamp, AudioValueRange,
    kAudioFormatFlagsNativeFloatPacked, kAudioFormatLinearPCM,
};
use objc2_core_foundation::{CFRetained, CFString};

use mirelia_audio::events::{EventKind, EventSink};
use mirelia_audio::output::{
    DeviceInfo, OutputBackend, OutputError, OutputStream, RenderCallback, RenderInfo, ShareMode,
    StreamFormat, StreamOptions,
};

type OSStatus = i32;

const SYSTEM_OBJECT: AudioObjectID = kAudioObjectSystemObject as AudioObjectID;

/// CoreAudio render backend. Create one per engine.
pub struct CoreAudioBackend;

impl CoreAudioBackend {
    /// Creates the backend. CoreAudio needs no per-thread setup.
    #[allow(clippy::new_without_default)]
    pub fn new() -> Self {
        Self
    }
}

// ---- property access ----------------------------------------------------

fn address(
    selector: AudioObjectPropertySelector,
    scope: AudioObjectPropertyScope,
) -> AudioObjectPropertyAddress {
    AudioObjectPropertyAddress {
        mSelector: selector,
        mScope: scope,
        mElement: kAudioObjectPropertyElementMain,
    }
}

fn global(selector: AudioObjectPropertySelector) -> AudioObjectPropertyAddress {
    address(selector, kAudioObjectPropertyScopeGlobal)
}

fn output(selector: AudioObjectPropertySelector) -> AudioObjectPropertyAddress {
    address(selector, kAudioObjectPropertyScopeOutput)
}

/// Renders an `OSStatus` the way Apple's tools do: as a four-character code
/// when it is one (most HAL errors are), as a number otherwise.
fn status_text(status: OSStatus) -> String {
    let bytes = status.to_be_bytes();
    if bytes.iter().all(|b| b.is_ascii_graphic() || *b == b' ') {
        format!("'{}' ({status})", String::from_utf8_lossy(&bytes))
    } else {
        status.to_string()
    }
}

fn status_error(context: &str, status: OSStatus) -> OutputError {
    let message = format!("{context}: {}", status_text(status));
    if status == kAudioHardwareBadObjectError || status == kAudioHardwareBadDeviceError {
        OutputError::DeviceLost(message)
    } else if status == kAudioDevicePermissionsError {
        OutputError::DeviceBusy(message)
    } else if status == kAudioDeviceUnsupportedFormatError {
        OutputError::Format(message)
    } else {
        OutputError::Internal(message)
    }
}

fn check(context: &str, status: OSStatus) -> Result<(), OutputError> {
    if status == 0 {
        Ok(())
    } else {
        Err(status_error(context, status))
    }
}

/// Reads a fixed-size property. `T` must be the plain-data type the HAL
/// documents for the property.
fn get<T: Copy>(object: AudioObjectID, addr: AudioObjectPropertyAddress) -> Result<T, OSStatus> {
    let mut value = MaybeUninit::<T>::zeroed();
    let mut size = size_of::<T>() as u32;
    // SAFETY: `value` has room for `size` bytes, and the HAL writes at most
    // that many.
    let status = unsafe {
        AudioObjectGetPropertyData(
            object,
            NonNull::from(&addr),
            0,
            ptr::null(),
            NonNull::from(&mut size),
            NonNull::from(&mut value).cast(),
        )
    };
    if status != 0 {
        return Err(status);
    }
    // SAFETY: zero-initialized plain data, overwritten by the HAL.
    Ok(unsafe { value.assume_init() })
}

/// Writes a fixed-size property.
fn set<T: Copy>(
    object: AudioObjectID,
    addr: AudioObjectPropertyAddress,
    value: T,
) -> Result<(), OSStatus> {
    // SAFETY: `value` is `size_of::<T>()` readable bytes.
    let status = unsafe {
        AudioObjectSetPropertyData(
            object,
            NonNull::from(&addr),
            0,
            ptr::null(),
            size_of::<T>() as u32,
            NonNull::from(&value).cast(),
        )
    };
    if status == 0 { Ok(()) } else { Err(status) }
}

/// Reads an array property whose size is only known at run time.
fn get_array<T: Copy>(
    object: AudioObjectID,
    addr: AudioObjectPropertyAddress,
) -> Result<Vec<T>, OSStatus> {
    let mut size = 0u32;
    // SAFETY: `size` is a valid out pointer.
    let status = unsafe {
        AudioObjectGetPropertyDataSize(
            object,
            NonNull::from(&addr),
            0,
            ptr::null(),
            NonNull::from(&mut size),
        )
    };
    if status != 0 {
        return Err(status);
    }
    let mut values = Vec::<T>::with_capacity(size as usize / size_of::<T>());
    if values.capacity() == 0 {
        return Ok(values);
    }
    let mut size = (values.capacity() * size_of::<T>()) as u32;
    // SAFETY: the vector has capacity for `size` bytes; the HAL reports in
    // `size` how many it wrote, and only that many elements are exposed.
    let status = unsafe {
        AudioObjectGetPropertyData(
            object,
            NonNull::from(&addr),
            0,
            ptr::null(),
            NonNull::from(&mut size),
            NonNull::new_unchecked(values.as_mut_ptr()).cast(),
        )
    };
    if status != 0 {
        return Err(status);
    }
    // SAFETY: the HAL initialized `size` bytes of plain data.
    unsafe { values.set_len(size as usize / size_of::<T>()) };
    Ok(values)
}

/// Reads a `CFStringRef` property (returned retained) as a Rust string.
fn get_string(object: AudioObjectID, addr: AudioObjectPropertyAddress) -> Result<String, OSStatus> {
    let raw = get::<*const CFString>(object, addr)?;
    let Some(raw) = NonNull::new(raw.cast_mut()) else {
        return Ok(String::new());
    };
    // SAFETY: the HAL hands out string properties with a +1 retain count,
    // which `CFRetained` takes over and releases.
    let string: CFRetained<CFString> = unsafe { CFRetained::from_raw(raw) };
    Ok(string.to_string())
}

// ---- devices --------------------------------------------------------------

fn default_output_device() -> Result<AudioObjectID, OutputError> {
    let id = get::<AudioObjectID>(
        SYSTEM_OBJECT,
        global(kAudioHardwarePropertyDefaultOutputDevice),
    )
    .map_err(|s| status_error("default output device", s))?;
    if id == kAudioObjectUnknown {
        return Err(OutputError::DeviceLost("no default output device".into()));
    }
    Ok(id)
}

/// Total output channels across the device's output streams; 0 for an
/// input-only device.
fn output_channels(device: AudioObjectID) -> Result<u32, OSStatus> {
    // The property is a variable-length AudioBufferList. `u64` elements keep
    // the buffer aligned for the pointers inside it.
    let words = get_array::<u64>(device, output(kAudioDevicePropertyStreamConfiguration))?;
    if words.len() * size_of::<u64>() < size_of::<u32>() {
        return Ok(0);
    }
    let list = words.as_ptr().cast::<AudioBufferList>();
    // SAFETY: the HAL wrote a well-formed list of `mNumberBuffers` buffers
    // into `words`; each read stays inside it.
    unsafe {
        let count = (*list).mNumberBuffers as usize;
        let first = ptr::addr_of!((*list).mBuffers).cast::<AudioBuffer>();
        let end = words
            .as_ptr()
            .cast::<u8>()
            .add(words.len() * size_of::<u64>());
        let mut channels = 0u32;
        for i in 0..count {
            let buffer = first.add(i);
            if buffer.add(1).cast::<u8>() > end {
                break;
            }
            channels += (*buffer).mNumberChannels;
        }
        Ok(channels)
    }
}

fn device_uid(device: AudioObjectID) -> Result<String, OutputError> {
    get_string(device, global(kAudioDevicePropertyDeviceUID))
        .map_err(|s| status_error("device UID", s))
}

fn nominal_rate(device: AudioObjectID) -> Result<f64, OutputError> {
    get::<f64>(device, global(kAudioDevicePropertyNominalSampleRate))
        .map_err(|s| status_error("nominal sample rate", s))
}

/// Resolves a device UID (None = system default) to a device with outputs.
fn resolve(device_id: Option<&str>) -> Result<AudioObjectID, OutputError> {
    let Some(uid) = device_id else {
        return default_output_device();
    };

    let uid_string = CFString::from_str(uid);
    let qualifier: *const CFString = &*uid_string;
    let addr = global(kAudioHardwarePropertyTranslateUIDToDevice);
    let mut device: AudioObjectID = kAudioObjectUnknown;
    let mut size = size_of::<AudioObjectID>() as u32;
    // SAFETY: the qualifier is one `CFStringRef`, alive for the call; the
    // output is one `AudioObjectID`.
    let status = unsafe {
        AudioObjectGetPropertyData(
            SYSTEM_OBJECT,
            NonNull::from(&addr),
            size_of::<*const CFString>() as u32,
            NonNull::from(&qualifier).cast().as_ptr(),
            NonNull::from(&mut size),
            NonNull::from(&mut device).cast(),
        )
    };
    check("translate device UID", status)?;
    if device == kAudioObjectUnknown {
        return Err(OutputError::DeviceLost(format!("device '{uid}' not found")));
    }
    Ok(device)
}

fn device_info(device: AudioObjectID, is_default: bool) -> Result<DeviceInfo, OutputError> {
    let channels =
        output_channels(device).map_err(|s| status_error("output stream configuration", s))?;
    if channels == 0 {
        return Err(OutputError::Unsupported(format!(
            "device {} has no output channels",
            device_uid(device)?
        )));
    }
    Ok(DeviceInfo {
        id: device_uid(device)?,
        name: get_string(device, global(kAudioObjectPropertyName))
            .unwrap_or_else(|_| "(unknown)".to_string()),
        is_default,
        native_rate: nominal_rate(device)?.round() as u32,
        native_channels: u16::try_from(channels).unwrap_or(u16::MAX),
    })
}

/// Frames between the block a render callback fills and the speaker, in
/// device frames: the IO buffer itself, the safety offset, and the device
/// and stream latencies. Properties a device does not report count as 0.
fn presentation_delay_frames(device: AudioObjectID) -> u32 {
    let read = |object, addr| get::<u32>(object, addr).unwrap_or(0);
    let stream_latency = get_array::<AudioObjectID>(device, output(kAudioDevicePropertyStreams))
        .ok()
        .and_then(|streams| streams.first().copied())
        .map_or(0, |stream| {
            read(stream, global(kAudioStreamPropertyLatency))
        });
    read(device, global(kAudioDevicePropertyBufferFrameSize))
        + read(device, output(kAudioDevicePropertySafetyOffset))
        + read(device, output(kAudioDevicePropertyLatency))
        + stream_latency
}

// ---- hog mode -------------------------------------------------------------

/// Polls until the device reports `rate` as its nominal rate, which the HAL
/// applies asynchronously after a set. False after two seconds or when the
/// device stops answering.
fn wait_for_rate(device: AudioObjectID, rate: f64) -> bool {
    let deadline = Instant::now() + Duration::from_secs(2);
    loop {
        match nominal_rate(device) {
            Ok(current) if current == rate => return true,
            Ok(_) if Instant::now() < deadline => std::thread::sleep(Duration::from_millis(10)),
            _ => return false,
        }
    }
}

/// Exclusive access to one device at one nominal rate. `Drop` puts back the
/// rate it found and releases hog mode.
///
/// Hogging the system default device makes macOS move the default to another
/// device until hog mode is released, and then move it back.
struct Hog {
    device: AudioObjectID,
    previous_rate: Option<f64>,
    /// Whether `device` was the system default when hog mode was taken.
    was_default: bool,
}

impl Hog {
    fn acquire(device: AudioObjectID, rate: u32) -> Result<Self, OutputError> {
        let rate = f64::from(rate);
        let hog = global(kAudioDevicePropertyHogMode);
        let owner = get::<i32>(device, hog).map_err(|s| status_error("hog mode", s))?;
        if owner != -1 {
            return Err(OutputError::DeviceBusy(format!(
                "device is in hog mode for process {owner}"
            )));
        }

        let ranges = get_array::<AudioValueRange>(
            device,
            global(kAudioDevicePropertyAvailableNominalSampleRates),
        )
        .map_err(|s| status_error("available sample rates", s))?;
        if !ranges
            .iter()
            .any(|r| r.mMinimum <= rate && rate <= r.mMaximum)
        {
            return Err(OutputError::Format(format!(
                "device does not support {rate} Hz"
            )));
        }

        let was_default = default_output_device().ok() == Some(device);
        // A set toggles hog mode for the calling process and ignores the
        // value passed in; with no owner, it takes it.
        let pid = std::process::id() as i32;
        set(device, hog, pid).map_err(|s| status_error("take hog mode", s))?;
        if get::<i32>(device, hog) != Ok(pid) {
            return Err(OutputError::DeviceBusy("device refused hog mode".into()));
        }
        // From here on every early return releases hog mode through `Drop`.
        let mut this = Self {
            device,
            previous_rate: None,
            was_default,
        };

        let current = nominal_rate(device)?;
        if current != rate {
            set(device, global(kAudioDevicePropertyNominalSampleRate), rate)
                .map_err(|s| status_error("set nominal sample rate", s))?;
            this.previous_rate = Some(current);
            // Initializing the unit before the change lands would make AUHAL
            // convert to the old rate.
            if !wait_for_rate(device, rate) {
                return Err(OutputError::Format(format!(
                    "device did not switch to {rate} Hz"
                )));
            }
        }
        Ok(this)
    }
}

impl Drop for Hog {
    fn drop(&mut self) {
        // Best effort: the device may be gone, and then there is nothing to
        // restore. Waiting for the rate matters when the engine opens the
        // next exclusive stream right away: it would otherwise read the rate
        // being replaced and later restore that one instead of the user's.
        if let Some(rate) = self.previous_rate
            && set(
                self.device,
                global(kAudioDevicePropertyNominalSampleRate),
                rate,
            )
            .is_ok()
        {
            wait_for_rate(self.device, rate);
        }
        // Toggling while another owner holds it would do nothing, but toggling
        // after the HAL already dropped ours would take it again.
        let hog = global(kAudioDevicePropertyHogMode);
        if get::<i32>(self.device, hog) == Ok(std::process::id() as i32)
            && set(self.device, hog, -1i32).is_ok()
            && self.was_default
        {
            // The engine reopens right after a close when the format
            // changes, and an open for "system default" must find this
            // device again rather than the one macOS moved the default to.
            // Bounded, because the user may have picked another default
            // meanwhile.
            let deadline = Instant::now() + Duration::from_secs(1);
            while default_output_device().ok() != Some(self.device) && Instant::now() < deadline {
                std::thread::sleep(Duration::from_millis(10));
            }
        }
    }
}

// ---- device events --------------------------------------------------------

/// What the listener blocks share. They run on `DeviceWatch::queue`, never
/// on the IO thread, so the mutex is legal there. The sink cannot be fed
/// from the render callback instead: a device that disappears stops calling
/// it.
struct WatchState {
    /// Taken by `DeviceWatch::drop`. A block already queued when the stream
    /// closes still runs, and the next stream's sink feeds the same
    /// single-producer ring, so a closed stream must not push any more.
    sink: Mutex<Option<EventSink>>,
    device: AudioObjectID,
    lost: AtomicBool,
}

impl WatchState {
    fn push(&self, kind: EventKind) {
        if let Ok(mut sink) = self.sink.lock()
            && let Some(sink) = sink.as_mut()
        {
            sink.push(kind, 0, 0);
        }
    }

    fn report_lost(&self) {
        if !self.lost.swap(true, Ordering::AcqRel) {
            self.push(EventKind::DeviceLost);
        }
    }
}

type ListenerBlock = RcBlock<dyn Fn(u32, NonNull<AudioObjectPropertyAddress>)>;

/// One stream's property listeners: default-device switches and loss of the
/// stream's device. `Drop` removes them and takes the sink. A block still
/// queued at that point holds its own reference to `WatchState`, so it stays
/// safe to run and finds no sink to push to.
struct DeviceWatch {
    state: Arc<WatchState>,
    queue: DispatchRetained<DispatchQueue>,
    listeners: Vec<(AudioObjectID, AudioObjectPropertyAddress, ListenerBlock)>,
}

// SAFETY: the blocks are reference counted atomically (`Block_release`) and
// only ever invoked by the HAL on `queue`; this struct only adds and removes
// them, which the HAL allows from any thread.
unsafe impl Send for DeviceWatch {}

impl DeviceWatch {
    /// Registers the listeners. One that fails to register is left out:
    /// playback still works without it, just without that notification.
    ///
    /// `follow_default` is false for exclusive streams: their own hog mode
    /// moves the system default off the device, and reporting that switch
    /// would make the host reopen the stream it just opened.
    fn register(device: AudioObjectID, sink: EventSink, follow_default: bool) -> Self {
        let state = Arc::new(WatchState {
            sink: Mutex::new(Some(sink)),
            device,
            lost: AtomicBool::new(false),
        });
        let mut watch = Self {
            state: state.clone(),
            queue: DispatchQueue::new("mirelia.coreaudio.device-watch", None),
            listeners: Vec::new(),
        };

        if follow_default {
            let s = state.clone();
            watch.add(
                SYSTEM_OBJECT,
                global(kAudioHardwarePropertyDefaultOutputDevice),
                RcBlock::new(move |_, _| s.push(EventKind::DeviceChanged)),
            );
        }

        let s = state.clone();
        watch.add(
            device,
            global(kAudioDevicePropertyDeviceIsAlive),
            RcBlock::new(move |_, _| {
                if get::<u32>(s.device, global(kAudioDevicePropertyDeviceIsAlive)) != Ok(1) {
                    s.report_lost();
                }
            }),
        );

        // Unplugging a USB device does not always change `DeviceIsAlive`
        // before the object goes away, so the device list is watched too.
        let s = state;
        watch.add(
            SYSTEM_OBJECT,
            global(kAudioHardwarePropertyDevices),
            RcBlock::new(move |_, _| {
                let present = get_array::<AudioObjectID>(
                    SYSTEM_OBJECT,
                    global(kAudioHardwarePropertyDevices),
                )
                .is_ok_and(|devices| devices.contains(&s.device));
                if !present {
                    s.report_lost();
                }
            }),
        );

        watch
    }

    fn add(
        &mut self,
        object: AudioObjectID,
        addr: AudioObjectPropertyAddress,
        block: ListenerBlock,
    ) {
        // SAFETY: the address and block are valid for the call; the HAL
        // copies the block, and `self.listeners` keeps the original for the
        // matching remove.
        let status = unsafe {
            AudioObjectAddPropertyListenerBlock(
                object,
                NonNull::from(&addr),
                Some(&self.queue),
                RcBlock::as_ptr(&block),
            )
        };
        if status == 0 {
            self.listeners.push((object, addr, block));
        }
    }
}

impl Drop for DeviceWatch {
    fn drop(&mut self) {
        for (object, addr, block) in &self.listeners {
            // SAFETY: the same object, address, queue and block that were
            // registered.
            unsafe {
                AudioObjectRemovePropertyListenerBlock(
                    *object,
                    NonNull::from(addr),
                    Some(&self.queue),
                    RcBlock::as_ptr(block),
                );
            }
        }
        if let Ok(mut sink) = self.state.sink.lock() {
            sink.take();
        }
    }
}

// ---- output unit ----------------------------------------------------------

/// Everything the render proc touches. Allocated before the unit starts and
/// freed only after it is disposed, so the proc never sees it change.
struct RenderState {
    callback: RenderCallback,
    info: RenderInfo,
    /// Set when a mono stream plays on a multichannel device: the unit is fed
    /// stereo and the proc copies each mono sample to both channels, since
    /// AUHAL would otherwise play a mono client on the left channel only.
    upmix: bool,
    /// Mono staging for `upmix`, sized to the unit's largest slice.
    scratch: Vec<f32>,
}

/// AUHAL render callback. Runs on the HAL's IO thread: no allocation, locks
/// or HAL calls.
unsafe extern "C-unwind" fn render_proc(
    ref_con: NonNull<c_void>,
    _flags: NonNull<AudioUnitRenderActionFlags>,
    _time: NonNull<AudioTimeStamp>,
    _bus: u32,
    frames: u32,
    data: *mut AudioBufferList,
) -> OSStatus {
    // SAFETY: `ref_con` is the `RenderState` registered with the unit, which
    // outlives it, and only this thread touches it while the unit runs.
    let state = unsafe { &mut *ref_con.cast::<RenderState>().as_ptr() };
    // SAFETY: the unit passes its own buffer list for this slice.
    let Some(list) = (unsafe { data.as_mut() }) else {
        return 0;
    };
    if list.mNumberBuffers == 0 || list.mBuffers[0].mData.is_null() {
        return 0;
    }
    let buffer = &mut list.mBuffers[0];
    let channels = buffer.mNumberChannels.max(1) as usize;
    let samples =
        (buffer.mDataByteSize as usize / size_of::<f32>()).min(frames as usize * channels);
    // SAFETY: the buffer holds `mDataByteSize` bytes of interleaved f32, the
    // format set on the unit's input scope.
    let out = unsafe { std::slice::from_raw_parts_mut(buffer.mData.cast::<f32>(), samples) };

    if !state.upmix {
        (state.callback)(out, &state.info);
        return 0;
    }
    for block in out.chunks_mut(state.scratch.len() * 2) {
        let mono = &mut state.scratch[..block.len() / 2];
        (state.callback)(mono, &state.info);
        for (pair, &sample) in block.as_chunks_mut::<2>().0.iter_mut().zip(mono.iter()) {
            *pair = [sample; 2];
        }
    }
    0
}

/// A running AUHAL instance. `Drop` stops and disposes it before freeing
/// the state its render proc uses.
struct Unit {
    instance: AudioUnit,
    state: *mut RenderState,
}

// SAFETY: an AudioUnit may be started, stopped and disposed from any thread,
// and `state` is only touched by the render proc until `Drop` frees it.
unsafe impl Send for Unit {}

impl Unit {
    fn set_property<T>(
        &self,
        context: &str,
        id: u32,
        scope: u32,
        value: &T,
    ) -> Result<(), OutputError> {
        // SAFETY: `value` is `size_of::<T>()` readable bytes of the type the
        // property expects.
        let status = unsafe {
            AudioUnitSetProperty(
                self.instance,
                id,
                scope,
                0,
                ptr::from_ref(value).cast(),
                size_of::<T>() as u32,
            )
        };
        check(context, status)
    }

    fn start(
        device: AudioObjectID,
        format: StreamFormat,
        device_channels: u32,
        callback: RenderCallback,
    ) -> Result<Self, OutputError> {
        let desc = AudioComponentDescription {
            componentType: kAudioUnitType_Output,
            componentSubType: kAudioUnitSubType_HALOutput,
            componentManufacturer: kAudioUnitManufacturer_Apple,
            componentFlags: 0,
            componentFlagsMask: 0,
        };
        // SAFETY: `desc` is valid for the call.
        let component = unsafe { AudioComponentFindNext(ptr::null_mut(), NonNull::from(&desc)) };
        if component.is_null() {
            return Err(OutputError::Internal("AUHAL component not found".into()));
        }
        let mut instance: AudioUnit = ptr::null_mut();
        // SAFETY: `component` came from `AudioComponentFindNext`.
        check("create AUHAL", unsafe {
            AudioComponentInstanceNew(component, NonNull::from(&mut instance))
        })?;

        let upmix = format.channels == 1 && device_channels >= 2;
        // From here on every early return disposes the unit through `Drop`.
        let unit = Self {
            instance,
            state: Box::into_raw(Box::new(RenderState {
                callback,
                info: RenderInfo::default(),
                upmix,
                scratch: Vec::new(),
            })),
        };

        unit.set_property(
            "set current device",
            kAudioOutputUnitProperty_CurrentDevice,
            kAudioUnitScope_Global,
            &device,
        )?;

        let client_channels = if upmix { 2 } else { u32::from(format.channels) };
        let bytes_per_frame = client_channels * size_of::<f32>() as u32;
        let asbd = AudioStreamBasicDescription {
            mSampleRate: f64::from(format.sample_rate),
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagsNativeFloatPacked,
            mBytesPerPacket: bytes_per_frame,
            mFramesPerPacket: 1,
            mBytesPerFrame: bytes_per_frame,
            mChannelsPerFrame: client_channels,
            mBitsPerChannel: 32,
            mReserved: 0,
        };
        unit.set_property(
            "set stream format",
            kAudioUnitProperty_StreamFormat,
            kAudioUnitScope_Input,
            &asbd,
        )?;

        let render = AURenderCallbackStruct {
            inputProc: Some(render_proc),
            inputProcRefCon: unit.state.cast(),
        };
        unit.set_property(
            "set render callback",
            kAudioUnitProperty_SetRenderCallback,
            kAudioUnitScope_Input,
            &render,
        )?;

        // SAFETY: the unit is configured and not running.
        check("initialize AUHAL", unsafe {
            AudioUnitInitialize(unit.instance)
        })?;

        let mut max_frames = 0u32;
        let mut size = size_of::<u32>() as u32;
        // SAFETY: the output is one `u32`.
        check("maximum frames per slice", unsafe {
            AudioUnitGetProperty(
                unit.instance,
                kAudioUnitProperty_MaximumFramesPerSlice,
                kAudioUnitScope_Global,
                0,
                NonNull::from(&mut max_frames).cast(),
                NonNull::from(&mut size),
            )
        })?;

        // The delay is in device frames; the engine counts stream frames.
        let device_rate = nominal_rate(device)?;
        let delay = f64::from(presentation_delay_frames(device)) * f64::from(format.sample_rate)
            / device_rate;
        // SAFETY: the render proc does not run before `AudioOutputUnitStart`.
        unsafe {
            let state = &mut *unit.state;
            state.info.device_queued_frames = delay.round() as u32;
            if upmix {
                state.scratch = vec![0.0; max_frames.max(1) as usize];
            }
        }

        // SAFETY: the unit is initialized.
        check("start AUHAL", unsafe {
            AudioOutputUnitStart(unit.instance)
        })?;
        Ok(unit)
    }
}

impl Drop for Unit {
    fn drop(&mut self) {
        // SAFETY: `instance` is a live unit owned by this struct. Stopping
        // returns only once the render proc has finished, and disposing ends
        // every callback, so `state` is unused when it is freed.
        unsafe {
            AudioOutputUnitStop(self.instance);
            AudioUnitUninitialize(self.instance);
            AudioComponentInstanceDispose(self.instance);
            drop(Box::from_raw(self.state));
        }
    }
}

// ---- backend --------------------------------------------------------------

impl OutputBackend for CoreAudioBackend {
    fn name(&self) -> &'static str {
        "coreaudio"
    }

    fn enumerate(&mut self) -> Result<Vec<DeviceInfo>, OutputError> {
        let ids = get_array::<AudioObjectID>(SYSTEM_OBJECT, global(kAudioHardwarePropertyDevices))
            .map_err(|s| status_error("list devices", s))?;
        let default = default_output_device().ok();
        // A device that fails a query is skipped rather than failing the
        // list: it is usually one being unplugged right now.
        Ok(ids
            .into_iter()
            .filter(|&id| output_channels(id).is_ok_and(|n| n > 0))
            .filter_map(|id| device_info(id, Some(id) == default).ok())
            .collect())
    }

    fn probe_device(&mut self, device_id: Option<&str>) -> Result<DeviceInfo, OutputError> {
        device_info(resolve(device_id)?, device_id.is_none())
    }

    fn open_stream(
        &mut self,
        device_id: Option<&str>,
        format: StreamFormat,
        options: StreamOptions,
        callback: RenderCallback,
        events: EventSink,
    ) -> Result<Box<dyn OutputStream>, OutputError> {
        let device = resolve(device_id)?;
        let device_channels =
            output_channels(device).map_err(|s| status_error("output stream configuration", s))?;
        if device_channels == 0 {
            return Err(OutputError::Unsupported(
                "device has no output channels".into(),
            ));
        }
        let hog = match options.mode {
            ShareMode::Shared => None,
            ShareMode::Exclusive => Some(Hog::acquire(device, format.sample_rate)?),
        };
        let unit = Unit::start(device, format, device_channels, callback)?;
        Ok(Box::new(CoreAudioStream {
            format,
            _unit: unit,
            _watch: DeviceWatch::register(device, events, hog.is_none()),
            _hog: hog,
        }))
    }
}

/// An open stream. Fields drop in declaration order: the unit stops before
/// the listeners go, and hog mode and the device rate are restored last,
/// once nothing plays through the device any more.
struct CoreAudioStream {
    format: StreamFormat,
    _unit: Unit,
    _watch: DeviceWatch,
    _hog: Option<Hog>,
}

impl OutputStream for CoreAudioStream {
    fn format(&self) -> StreamFormat {
        self.format
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Runs `render_proc` over one interleaved buffer of `frames` frames,
    /// with a callback that writes 1, 2, 3, ... across calls.
    fn render(upmix: bool, scratch: usize, channels: u32, frames: u32) -> Vec<f32> {
        let mut next = 0.0f32;
        let mut state = RenderState {
            callback: Box::new(move |buf: &mut [f32], _: &RenderInfo| {
                for sample in buf {
                    next += 1.0;
                    *sample = next;
                }
            }),
            info: RenderInfo::default(),
            upmix,
            scratch: vec![0.0; scratch],
        };
        let mut out = vec![0.0f32; (frames * channels) as usize];
        let mut list = AudioBufferList {
            mNumberBuffers: 1,
            mBuffers: [AudioBuffer {
                mNumberChannels: channels,
                mDataByteSize: (out.len() * size_of::<f32>()) as u32,
                mData: out.as_mut_ptr().cast(),
            }],
        };
        let mut flags = AudioUnitRenderActionFlags(0);
        // SAFETY: zeroed plain data; the proc does not read the timestamp.
        let mut time: AudioTimeStamp = unsafe { std::mem::zeroed() };
        // SAFETY: every pointer is valid for the call.
        let status = unsafe {
            render_proc(
                NonNull::from(&mut state).cast(),
                NonNull::from(&mut flags),
                NonNull::from(&mut time),
                0,
                frames,
                &mut list,
            )
        };
        assert_eq!(status, 0);
        out
    }

    #[test]
    fn interleaved_stream_is_rendered_in_place() {
        let out = render(false, 0, 2, 4);
        assert_eq!(out, [1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0]);
    }

    #[test]
    fn mono_is_copied_to_both_channels_across_scratch_chunks() {
        // Five frames through a three-frame scratch: two callback calls.
        let out = render(true, 3, 2, 5);
        assert_eq!(out, [1.0, 1.0, 2.0, 2.0, 3.0, 3.0, 4.0, 4.0, 5.0, 5.0]);
    }

    // The device tests below pass vacuously on a machine without audio
    // devices, such as a CI runner.

    #[test]
    fn enumerated_devices_round_trip_through_probe() {
        let mut backend = CoreAudioBackend::new();
        let devices = backend.enumerate().unwrap();
        assert!(devices.iter().filter(|d| d.is_default).count() <= 1);
        for device in &devices {
            assert!(device.native_rate > 0 && device.native_channels > 0);
            let probed = backend.probe_device(Some(&device.id)).unwrap();
            assert_eq!(probed.id, device.id);
            assert_eq!(probed.name, device.name);
        }
    }

    #[test]
    fn unknown_uid_is_device_lost() {
        let result = CoreAudioBackend::new().probe_device(Some("mirelia-test:no-such-device"));
        assert!(matches!(result, Err(OutputError::DeviceLost(_))));
    }
}
