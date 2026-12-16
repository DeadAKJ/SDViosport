use std::collections::{HashMap, VecDeque};
use std::fs::{self, File};
use std::io::Write;
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock};

use crate::bytes_to_str;
use crate::mmap_file::MappedReadOnlyFile;

const VAULT_MAGIC: u32 = 0x5456_4453; // "SDVT"
const VAULT_VERSION_V2: u32 = 2;
pub const PAGE_HEADER_SIZE: usize = 16384; // 16 KB Apple Silicon VM page alignment

struct MappedVault {
    _file: MappedReadOnlyFile,
}

struct PendingUnmap {
    release_frame: u64,
    _mapped: MappedVault,
}

struct VaultRegistry {
    next_id: u64,
    active: HashMap<u64, MappedVault>,
    deferred: VecDeque<PendingUnmap>,
}

impl VaultRegistry {
    fn new() -> Self {
        Self {
            next_id: 1,
            active: HashMap::new(),
            deferred: VecDeque::new(),
        }
    }
}

static VAULTS: OnceLock<Mutex<VaultRegistry>> = OnceLock::new();
static CURRENT_FRAME: AtomicU64 = AtomicU64::new(0);

fn vaults() -> &'static Mutex<VaultRegistry> {
    VAULTS.get_or_init(|| Mutex::new(VaultRegistry::new()))
}

#[no_mangle]
pub unsafe extern "C" fn sdv_texvault_write_v2(
    path_ptr: *const u8,
    path_len: usize,
    width: i32,
    height: i32,
    rgba_ptr: *const u8,
    rgba_len: usize,
) -> i32 {
    if rgba_ptr.is_null() || width <= 0 || height <= 0 {
        return -1;
    }
    let Some(path_str) = bytes_to_str(path_ptr, path_len) else {
        return -1;
    };
    let expected = (width as usize).saturating_mul(height as usize).saturating_mul(4);
    if expected == 0 || rgba_len != expected {
        return -1;
    }

    let dest = Path::new(path_str);
    if let Some(parent) = dest.parent() {
        let _ = fs::create_dir_all(parent);
    }

    let mut header = [0u8; PAGE_HEADER_SIZE];
    header[0..4].copy_from_slice(&VAULT_MAGIC.to_le_bytes());
    header[4..8].copy_from_slice(&VAULT_VERSION_V2.to_le_bytes());
    header[8..12].copy_from_slice(&width.to_le_bytes());
    header[12..16].copy_from_slice(&height.to_le_bytes());
    header[16..20].copy_from_slice(&(PAGE_HEADER_SIZE as u32).to_le_bytes());
    header[20..28].copy_from_slice(&(expected as u64).to_le_bytes());

    let pixels = std::slice::from_raw_parts(rgba_ptr, expected);
    let tmp = dest.with_extension("rgba.tmp");
    match File::create(&tmp).and_then(|mut f| {
        f.write_all(&header)?;
        f.write_all(pixels)?;
        f.sync_all()
    }) {
        Ok(()) => {
            if fs::rename(&tmp, dest).is_ok() {
                0
            } else {
                let _ = fs::remove_file(&tmp);
                -1
            }
        }
        Err(_) => {
            let _ = fs::remove_file(&tmp);
            -1
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn sdv_texvault_map_v2(
    path_ptr: *const u8,
    path_len: usize,
    out_handle: *mut u64,
    out_width: *mut i32,
    out_height: *mut i32,
    out_pixel_ptr: *mut *const u8,
    out_pixel_len: *mut usize,
) -> i32 {
    if out_handle.is_null()
        || out_width.is_null()
        || out_height.is_null()
        || out_pixel_ptr.is_null()
        || out_pixel_len.is_null()
    {
        return -1;
    }
    let Some(path_str) = bytes_to_str(path_ptr, path_len) else {
        return -1;
    };
    let Ok(file) = MappedReadOnlyFile::open(Path::new(path_str)) else {
        return -1;
    };
    let data = file.as_slice();
    if data.len() < PAGE_HEADER_SIZE {
        return -1;
    }

    let magic = u32::from_le_bytes([data[0], data[1], data[2], data[3]]);
    let version = u32::from_le_bytes([data[4], data[5], data[6], data[7]]);
    let width = i32::from_le_bytes([data[8], data[9], data[10], data[11]]);
    let height = i32::from_le_bytes([data[12], data[13], data[14], data[15]]);
    let pixel_offset = u32::from_le_bytes([data[16], data[17], data[18], data[19]]) as usize;
    let pixel_len = u64::from_le_bytes([
        data[20], data[21], data[22], data[23], data[24], data[25], data[26], data[27],
    ]) as usize;

    if magic != VAULT_MAGIC || version != VAULT_VERSION_V2 || width <= 0 || height <= 0 {
        return -1;
    }
    if pixel_offset < PAGE_HEADER_SIZE || pixel_offset % PAGE_HEADER_SIZE != 0 {
        return -1;
    }
    let expected = (width as usize).saturating_mul(height as usize).saturating_mul(4);
    if pixel_len != expected || pixel_offset.saturating_add(pixel_len) != data.len() {
        return -1;
    }

    let ptr = file.as_ptr().add(pixel_offset);
    let mapped = MappedVault {
        _file: file,
    };

    let Ok(mut guard) = vaults().lock() else {
        return -1;
    };
    let id = guard.next_id;
    guard.next_id = guard.next_id.wrapping_add(1).max(1);
    guard.active.insert(id, mapped);

    *out_handle = id;
    *out_width = width;
    *out_height = height;
    *out_pixel_ptr = ptr;
    *out_pixel_len = pixel_len;
    0
}

#[no_mangle]
pub extern "C" fn sdv_texvault_defer_unmap(handle: u64) {
    if handle == 0 {
        return;
    }
    if let Ok(mut guard) = vaults().lock() {
        if let Some(mapped) = guard.active.remove(&handle) {
            let release_frame = CURRENT_FRAME.load(Ordering::Relaxed).saturating_add(3);
            guard.deferred.push_back(PendingUnmap {
                release_frame,
                _mapped: mapped,
            });
        }
    }
}

#[no_mangle]
pub extern "C" fn sdv_texvault_unmap_now(handle: u64) {
    if handle == 0 {
        return;
    }
    if let Ok(mut guard) = vaults().lock() {
        guard.active.remove(&handle);
    }
}

#[no_mangle]
pub extern "C" fn sdv_texvault_tick_frame() -> u32 {
    let frame = CURRENT_FRAME.fetch_add(1, Ordering::Relaxed).saturating_add(1);
    let Ok(mut guard) = vaults().lock() else {
        return 0;
    };
    let mut unmapped = 0u32;
    while let Some(front) = guard.deferred.front() {
        if front.release_frame <= frame {
            guard.deferred.pop_front();
            unmapped += 1;
        } else {
            break;
        }
    }
    unmapped
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn texvault_v2_page_aligned_and_deferred_unmap() {
        let dir = std::env::temp_dir().join("sdv_native_texvault_test");
        let _ = fs::create_dir_all(&dir);
        let path = dir.join("sheet.rgba");
        let path_str = path.to_string_lossy();

        let rgba = vec![0xABu8; 4 * 4 * 4];
        unsafe {
            assert_eq!(
                sdv_texvault_write_v2(
                    path_str.as_ptr(),
                    path_str.len(),
                    4,
                    4,
                    rgba.as_ptr(),
                    rgba.len()
                ),
                0
            );
            let file_len = fs::metadata(&path).unwrap().len();
            assert_eq!(file_len, (PAGE_HEADER_SIZE + rgba.len()) as u64);

            let mut handle = 0u64;
            let mut w = 0i32;
            let mut h = 0i32;
            let mut ptr: *const u8 = std::ptr::null();
            let mut len = 0usize;
            assert_eq!(
                sdv_texvault_map_v2(
                    path_str.as_ptr(),
                    path_str.len(),
                    &mut handle,
                    &mut w,
                    &mut h,
                    &mut ptr,
                    &mut len
                ),
                0
            );
            assert_ne!(handle, 0);
            assert_eq!((w, h, len), (4, 4, 64));
            assert_eq!(std::slice::from_raw_parts(ptr, len), rgba.as_slice());

            sdv_texvault_defer_unmap(handle);
            assert_eq!(sdv_texvault_tick_frame(), 0);
            assert_eq!(sdv_texvault_tick_frame(), 0);
            assert_eq!(sdv_texvault_tick_frame(), 1);
        }

        let _ = fs::remove_dir_all(&dir);
    }
}
