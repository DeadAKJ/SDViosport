#![allow(clippy::missing_safety_doc)]

pub mod audio;
pub mod mmap_file;
pub mod sdvpak;
pub mod texture_vault;
pub mod tilemap;
pub mod xml_save;

use std::slice;

pub(crate) unsafe fn bytes_to_str<'a>(ptr: *const u8, len: usize) -> Option<&'a str> {
    if ptr.is_null() || len == 0 {
        return None;
    }
    let raw = slice::from_raw_parts(ptr, len);
    std::str::from_utf8(raw).ok()
}

pub(crate) fn alloc_ffi_buffer(data: Vec<u8>, out_ptr: *mut *mut u8, out_len: *mut usize) -> i32 {
    if out_ptr.is_null() || out_len.is_null() {
        return -1;
    }
    let len = data.len();
    let ptr = if len == 0 {
        std::ptr::null_mut()
    } else {
        let mut boxed = data.into_boxed_slice();
        let p = boxed.as_mut_ptr();
        std::mem::forget(boxed);
        p
    };
    unsafe {
        *out_ptr = ptr;
        *out_len = len;
    }
    0
}

#[no_mangle]
pub extern "C" fn sdv_native_version() -> u32 {
    1
}

#[no_mangle]
pub unsafe extern "C" fn sdv_native_free_buffer(ptr: *mut u8, len: usize) {
    if ptr.is_null() || len == 0 {
        return;
    }
    let slice = slice::from_raw_parts_mut(ptr, len);
    drop(Box::from_raw(slice as *mut [u8]));
}

/// Checks Apple code-signing status flags (`CS_DEBUGGED = 0x10000000`) to detect
/// whether JIT execution is permitted on this device (TrollStore / SideJIT / StikDebug).
/// Returns 1 if JIT is enabled, 0 otherwise.
#[no_mangle]
pub extern "C" fn sdv_check_jit_enabled() -> i32 {
    #[cfg(any(target_os = "ios", target_os = "macos"))]
    {
        const CS_OPS_STATUS: u32 = 0;
        const CS_DEBUGGED: u32 = 0x1000_0000;
        extern "C" {
            fn csops(
                pid: libc::pid_t,
                ops: u32,
                useraddr: *mut libc::c_void,
                usersize: libc::size_t,
            ) -> libc::c_int;
        }
        let mut flags: u32 = 0;
        let rc = unsafe {
            csops(
                libc::getpid(),
                CS_OPS_STATUS,
                (&mut flags as *mut u32).cast::<libc::c_void>(),
                std::mem::size_of::<u32>(),
            )
        };
        if rc == 0 && (flags & CS_DEBUGGED) != 0 {
            return 1;
        }
        0
    }
    #[cfg(not(any(target_os = "ios", target_os = "macos")))]
    {
        0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn version_and_buffer_roundtrip() {
        assert_eq!(sdv_native_version(), 1);
        let mut ptr: *mut u8 = std::ptr::null_mut();
        let mut len: usize = 0;
        assert_eq!(alloc_ffi_buffer(b"hello".to_vec(), &mut ptr, &mut len), 0);
        assert_eq!(len, 5);
        unsafe {
            assert_eq!(std::slice::from_raw_parts(ptr, len), b"hello");
            sdv_native_free_buffer(ptr, len);
        }
    }
}
