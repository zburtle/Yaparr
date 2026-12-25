//! DeepFilterNet3 behind four C functions. DeepFilterNet has a C interface of its own, but that one ends the whole program when a model cannot be read or
//! a frame fails; here every failure comes back to the caller. One stream each, 48 kHz mono, 480 samples (10 ms) at a time.

use std::ffi::c_char;
use std::panic::{catch_unwind, AssertUnwindSafe};

use df::tract::{DfParams, DfTract, ReduceMask, RuntimeParams};
use ndarray::{ArrayView2, ArrayViewMut2};

const FRAME: usize = 480;

pub struct Denoiser {
    model: DfTract,
    input: [f32; FRAME],
}

fn create(model: &[u8]) -> Result<Denoiser, String> {
    let params = DfParams::from_bytes(model).map_err(|e| format!("{e:#}"))?;
    // The same as DeepFilterNet's own program: no limit on how far noise is taken down, no post filter.
    let runtime = RuntimeParams::default_with_ch(1)
        .with_atten_lim(100.0)
        .with_thresholds(-15.0, 35.0, 35.0)
        .with_post_filter(0.0)
        .with_mask_reduce(ReduceMask::MAX);
    let model = DfTract::new(params, &runtime).map_err(|e| format!("{e:#}"))?;
    if model.hop_size != FRAME || model.sr != 48000 {
        return Err("the model works on frames of another size".into());
    }
    Ok(Denoiser { model, input: [0.0; FRAME] })
}

/// Makes a denoiser from the bytes of a model (a tar.gz of ONNX files). Null when it fails; `error` then holds why, as UTF-8 ending in a zero.
///
/// # Safety
/// `model` must point to `model_length` bytes and `error` to `error_length` writable ones.
#[no_mangle]
pub unsafe extern "C" fn yaparr_df_create(model: *const u8, model_length: usize, error: *mut c_char, error_length: usize) -> *mut Denoiser {
    let bytes = std::slice::from_raw_parts(model, model_length);
    let why = match catch_unwind(|| create(bytes)) {
        Ok(Ok(denoiser)) => return Box::into_raw(Box::new(denoiser)),
        Ok(Err(why)) => why,
        Err(_) => "the model could not be read".into(),
    };
    if error_length > 0 {
        let n = why.len().min(error_length - 1);
        std::ptr::copy_nonoverlapping(why.as_ptr(), error as *mut u8, n);
        *error.add(n) = 0;
    }
    std::ptr::null_mut()
}

/// The samples in one frame.
#[no_mangle]
pub extern "C" fn yaparr_df_frame_size() -> i32 {
    FRAME as i32
}

/// Cleans one frame (-1 to 1) in place. Returns 0, or -1 when it failed; the frame is then as it was, and the denoiser should be let go.
///
/// # Safety
/// `denoiser` must come from `yaparr_df_create`, be used by one thread at a time, and `frame` must hold a whole frame.
#[no_mangle]
pub unsafe extern "C" fn yaparr_df_process(denoiser: *mut Denoiser, frame: *mut f32) -> i32 {
    let denoiser = &mut *denoiser;
    let frame = std::slice::from_raw_parts_mut(frame, FRAME);
    denoiser.input.copy_from_slice(frame);
    let done = catch_unwind(AssertUnwindSafe(|| {
        let input = ArrayView2::from_shape((1, FRAME), &denoiser.input).ok()?;
        let output = ArrayViewMut2::from_shape((1, FRAME), &mut *frame).ok()?;
        denoiser.model.process(input, output).ok()
    }));
    if matches!(done, Ok(Some(_))) {
        return 0;
    }
    frame.copy_from_slice(&denoiser.input);
    -1
}

/// Lets a denoiser go.
///
/// # Safety
/// `denoiser` must come from `yaparr_df_create` and not be used afterwards.
#[no_mangle]
pub unsafe extern "C" fn yaparr_df_free(denoiser: *mut Denoiser) {
    if !denoiser.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| drop(Box::from_raw(denoiser))));
    }
}
