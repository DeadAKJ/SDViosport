use std::collections::HashMap;
use std::fs::{self, File};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::sync::{OnceLock, RwLock};

use crate::bytes_to_str;
use crate::mmap_file::MappedReadOnlyFile;

const SDVP_MAGIC: u32 = 0x5056_4453; // "SDVP"
const SDVP_VERSION: u32 = 1;
const HEADER_SIZE: usize = 32;
const INDEX_ENTRY_SIZE: usize = 32;
const PAYLOAD_ALIGN: usize = 16384; // 16 KB Apple Silicon page alignment

#[inline]
pub fn fnv1a_64(bytes: &[u8]) -> u64 {
    let mut hash: u64 = 0xcbf2_9ce4_8422_2325;
    for &b in bytes {
        hash ^= b as u64;
        hash = hash.wrapping_mul(0x0100_0000_01b3);
    }
    hash
}

pub fn normalize_key(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    for ch in raw.chars() {
        let c = if ch == '\\' { '/' } else { ch };
        if c == '/' && out.ends_with('/') {
            continue;
        }
        for lc in c.to_lowercase() {
            out.push(lc);
        }
    }
    out.trim_start_matches("./").trim_start_matches('/').to_string()
}

fn should_exclude(rel: &str, file_name: &str) -> bool {
    let lower_name = file_name.to_ascii_lowercase();
    if lower_name == "config.json"
        || lower_name == "manifest.json"
        || lower_name == ".ds_store"
        || lower_name.ends_with(".tmp")
        || lower_name.ends_with(".sdvpak")
        || lower_name.ends_with(".dll")
        || lower_name.ends_with(".pdb")
    {
        return true;
    }
    for seg in rel.split('/') {
        let ls = seg.to_ascii_lowercase();
        if ls.starts_with(".disabled_") || ls.starts_with(".disabled-") || ls == ".git" {
            return true;
        }
    }
    false
}

fn collect_files(root: &Path, cur: &Path, out: &mut Vec<(String, PathBuf)>) {
    let Ok(entries) = fs::read_dir(cur) else {
        return;
    };
    for entry in entries.flatten() {
        let p = entry.path();
        let name = entry.file_name().to_string_lossy().to_string();
        if let Ok(rel_path) = p.strip_prefix(root) {
            let rel_str = normalize_key(&rel_path.to_string_lossy());
            if should_exclude(&rel_str, &name) {
                continue;
            }
            if p.is_dir() {
                collect_files(root, &p, out);
            } else if p.is_file() {
                out.push((rel_str, p));
            }
        }
    }
}

#[inline]
fn align_up(v: usize, align: usize) -> usize {
    (v + align - 1) & !(align - 1)
}

#[derive(Clone, Copy)]
struct IndexEntry {
    hash: u64,
    path_offset: u32,
    path_len: u32,
    data_offset: u64,
    data_len: u64,
}

struct MappedPak {
    file: MappedReadOnlyFile,
    entry_count: u32,
    strings_offset: usize,
    entries: Vec<IndexEntry>,
}

impl MappedPak {
    fn open(path: &Path) -> Option<Self> {
        let file = MappedReadOnlyFile::open(path).ok()?;
        let data = file.as_slice();
        if data.len() < HEADER_SIZE {
            return None;
        }
        let magic = u32::from_le_bytes([data[0], data[1], data[2], data[3]]);
        let version = u32::from_le_bytes([data[4], data[5], data[6], data[7]]);
        if magic != SDVP_MAGIC || version != SDVP_VERSION {
            return None;
        }
        let entry_count = u32::from_le_bytes([data[8], data[9], data[10], data[11]]);
        let index_offset = u64::from_le_bytes([
            data[16], data[17], data[18], data[19], data[20], data[21], data[22], data[23],
        ]) as usize;
        let strings_offset = u64::from_le_bytes([
            data[24], data[25], data[26], data[27], data[28], data[29], data[30], data[31],
        ]) as usize;

        let index_end = index_offset.checked_add((entry_count as usize).checked_mul(INDEX_ENTRY_SIZE)?)?;
        if index_end > data.len() || strings_offset > data.len() {
            return None;
        }

        let mut entries = Vec::with_capacity(entry_count as usize);
        for i in 0..entry_count as usize {
            let base = index_offset + i * INDEX_ENTRY_SIZE;
            let hash = u64::from_le_bytes([
                data[base],
                data[base + 1],
                data[base + 2],
                data[base + 3],
                data[base + 4],
                data[base + 5],
                data[base + 6],
                data[base + 7],
            ]);
            let path_offset =
                u32::from_le_bytes([data[base + 8], data[base + 9], data[base + 10], data[base + 11]]);
            let path_len =
                u32::from_le_bytes([data[base + 12], data[base + 13], data[base + 14], data[base + 15]]);
            let data_offset = u64::from_le_bytes([
                data[base + 16],
                data[base + 17],
                data[base + 18],
                data[base + 19],
                data[base + 20],
                data[base + 21],
                data[base + 22],
                data[base + 23],
            ]);
            let data_len = u64::from_le_bytes([
                data[base + 24],
                data[base + 25],
                data[base + 26],
                data[base + 27],
                data[base + 28],
                data[base + 29],
                data[base + 30],
                data[base + 31],
            ]);

            let str_end = strings_offset
                .checked_add(path_offset as usize)?
                .checked_add(path_len as usize)?;
            let pay_end = usize::try_from(data_offset.checked_add(data_len)?).ok()?;
            if str_end > data.len() || pay_end > data.len() {
                return None;
            }
            entries.push(IndexEntry {
                hash,
                path_offset,
                path_len,
                data_offset,
                data_len,
            });
        }

        Some(Self {
            file,
            entry_count,
            strings_offset,
            entries,
        })
    }

    fn lookup(&self, raw_key: &str) -> Option<(*const u8, u64)> {
        let key = normalize_key(raw_key);
        let key_bytes = key.as_bytes();
        let target_hash = fnv1a_64(key_bytes);

        let pos = self
            .entries
            .binary_search_by_key(&target_hash, |e| e.hash)
            .ok()?;

        // Scan backwards & forwards in case of hash collision
        let mut start = pos;
        while start > 0 && self.entries[start - 1].hash == target_hash {
            start -= 1;
        }
        let data = self.file.as_slice();
        for e in &self.entries[start..] {
            if e.hash != target_hash {
                break;
            }
            let soff = self.strings_offset + e.path_offset as usize;
            let send = soff + e.path_len as usize;
            if &data[soff..send] == key_bytes {
                let ptr = unsafe { self.file.as_ptr().add(e.data_offset as usize) };
                return Some((ptr, e.data_len));
            }
        }
        None
    }
}

struct PakRegistry {
    next_id: u64,
    paks: HashMap<u64, MappedPak>,
}

impl PakRegistry {
    fn new() -> Self {
        Self {
            next_id: 1,
            paks: HashMap::new(),
        }
    }
}

static PAKS: OnceLock<RwLock<PakRegistry>> = OnceLock::new();

fn paks() -> &'static RwLock<PakRegistry> {
    PAKS.get_or_init(|| RwLock::new(PakRegistry::new()))
}

#[no_mangle]
pub unsafe extern "C" fn sdv_pak_build_from_dir(
    mods_dir_ptr: *const u8,
    mods_dir_len: usize,
    out_pak_ptr: *const u8,
    out_pak_len: usize,
    out_file_count: *mut u32,
    out_total_bytes: *mut u64,
) -> i32 {
    let Some(mods_dir_str) = bytes_to_str(mods_dir_ptr, mods_dir_len) else {
        return -1;
    };
    let Some(out_pak_str) = bytes_to_str(out_pak_ptr, out_pak_len) else {
        return -1;
    };

    let root = Path::new(mods_dir_str);
    if !root.is_dir() {
        return -1;
    }

    let mut files = Vec::new();
    collect_files(root, root, &mut files);

    struct Pending {
        hash: u64,
        key: String,
        path: PathBuf,
        path_offset: u32,
        len: u64,
        data_offset: u64,
    }

    let mut pending = Vec::with_capacity(files.len());
    for (key, path) in files {
        let len = fs::metadata(&path).map(|m| m.len()).unwrap_or(0);
        let hash = fnv1a_64(key.as_bytes());
        pending.push(Pending {
            hash,
            key,
            path,
            path_offset: 0,
            len,
            data_offset: 0,
        });
    }

    pending.sort_by(|a, b| a.hash.cmp(&b.hash).then_with(|| a.key.cmp(&b.key)));

    let mut strings_blob = Vec::new();
    for p in &mut pending {
        p.path_offset = strings_blob.len() as u32;
        strings_blob.extend_from_slice(p.key.as_bytes());
    }

    let index_offset = HEADER_SIZE;
    let strings_offset = index_offset + pending.len() * INDEX_ENTRY_SIZE;
    let mut cursor = align_up(strings_offset + strings_blob.len(), PAYLOAD_ALIGN);
    for p in &mut pending {
        p.data_offset = cursor as u64;
        cursor = align_up(cursor + (p.len as usize), PAYLOAD_ALIGN);
    }

    let dest = Path::new(out_pak_str);
    if let Some(parent) = dest.parent() {
        let _ = fs::create_dir_all(parent);
    }
    let tmp = dest.with_extension("sdvpak.tmp");
    let res = (|| -> std::io::Result<()> {
        let mut f = File::create(&tmp)?;
        let mut header = [0u8; HEADER_SIZE];
        header[0..4].copy_from_slice(&SDVP_MAGIC.to_le_bytes());
        header[4..8].copy_from_slice(&SDVP_VERSION.to_le_bytes());
        header[8..12].copy_from_slice(&(pending.len() as u32).to_le_bytes());
        header[16..24].copy_from_slice(&(index_offset as u64).to_le_bytes());
        header[24..32].copy_from_slice(&(strings_offset as u64).to_le_bytes());
        f.write_all(&header)?;

        for p in &pending {
            let mut rec = [0u8; INDEX_ENTRY_SIZE];
            rec[0..8].copy_from_slice(&p.hash.to_le_bytes());
            rec[8..12].copy_from_slice(&p.path_offset.to_le_bytes());
            rec[12..16].copy_from_slice(&(p.key.len() as u32).to_le_bytes());
            rec[16..24].copy_from_slice(&p.data_offset.to_le_bytes());
            rec[24..32].copy_from_slice(&p.len.to_le_bytes());
            f.write_all(&rec)?;
        }

        f.write_all(&strings_blob)?;

        let mut written = strings_offset + strings_blob.len();
        let zeros = vec![0u8; PAYLOAD_ALIGN];
        let mut copy_buf = vec![0u8; 64 * 1024];
        for p in &pending {
            let pad = (p.data_offset as usize).saturating_sub(written);
            if pad > 0 {
                f.write_all(&zeros[..pad])?;
                written += pad;
            }
            let mut src = File::open(&p.path)?;
            loop {
                let n = src.read(&mut copy_buf)?;
                if n == 0 {
                    break;
                }
                f.write_all(&copy_buf[..n])?;
                written += n;
            }
        }
        f.sync_all()?;
        Ok(())
    })();

    match res {
        Ok(()) => {
            if fs::rename(&tmp, dest).is_ok() {
                if !out_file_count.is_null() {
                    *out_file_count = pending.len() as u32;
                }
                if !out_total_bytes.is_null() {
                    *out_total_bytes = fs::metadata(dest).map(|m| m.len()).unwrap_or(0);
                }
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
pub unsafe extern "C" fn sdv_pak_open(path_ptr: *const u8, path_len: usize) -> u64 {
    let Some(path_str) = bytes_to_str(path_ptr, path_len) else {
        return 0;
    };
    let Some(pak) = MappedPak::open(Path::new(path_str)) else {
        return 0;
    };
    let Ok(mut guard) = paks().write() else {
        return 0;
    };
    let id = guard.next_id;
    guard.next_id = guard.next_id.wrapping_add(1).max(1);
    guard.paks.insert(id, pak);
    id
}

#[no_mangle]
pub extern "C" fn sdv_pak_close(handle: u64) {
    if handle == 0 {
        return;
    }
    if let Ok(mut guard) = paks().write() {
        guard.paks.remove(&handle);
    }
}

#[no_mangle]
pub unsafe extern "C" fn sdv_pak_lookup(
    handle: u64,
    key_ptr: *const u8,
    key_len: usize,
    out_ptr: *mut *const u8,
    out_len: *mut u64,
) -> i32 {
    if out_ptr.is_null() || out_len.is_null() {
        return -1;
    }
    let Some(key) = bytes_to_str(key_ptr, key_len) else {
        return -1;
    };
    let Ok(guard) = paks().read() else {
        return -1;
    };
    let Some(pak) = guard.paks.get(&handle) else {
        return -1;
    };
    match pak.lookup(key) {
        Some((ptr, len)) => {
            *out_ptr = ptr;
            *out_len = len;
            0
        }
        None => -1,
    }
}

#[no_mangle]
pub extern "C" fn sdv_pak_entry_count(handle: u64) -> u32 {
    let Ok(guard) = paks().read() else {
        return 0;
    };
    guard.paks.get(&handle).map(|p| p.entry_count).unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pak_build_and_case_insensitive_lookup() {
        let dir = std::env::temp_dir().join("sdv_native_pak_test");
        let _ = fs::remove_dir_all(&dir);
        let mods = dir.join("Mods");
        let pack_assets = mods.join("TestMod").join("assets");
        fs::create_dir_all(&pack_assets).unwrap();
        fs::write(pack_assets.join("TileSheet.png"), b"PNGDATA_12345").unwrap();
        fs::write(mods.join("TestMod").join("config.json"), b"{\"enabled\":true}").unwrap();
        fs::write(mods.join("TestMod").join("manifest.json"), b"{}").unwrap();

        let pak_path = dir.join("mods.sdvpak");
        let mods_s = mods.to_string_lossy();
        let pak_s = pak_path.to_string_lossy();

        unsafe {
            let mut count = 0u32;
            let mut total = 0u64;
            assert_eq!(
                sdv_pak_build_from_dir(
                    mods_s.as_ptr(),
                    mods_s.len(),
                    pak_s.as_ptr(),
                    pak_s.len(),
                    &mut count,
                    &mut total
                ),
                0
            );
            // config.json and manifest.json must be excluded so loose-file editing stays live
            assert_eq!(count, 1);

            let h = sdv_pak_open(pak_s.as_ptr(), pak_s.len());
            assert_ne!(h, 0);
            assert_eq!(sdv_pak_entry_count(h), 1);

            let mut ptr: *const u8 = std::ptr::null();
            let mut len = 0u64;
            let key = "testmod\\ASSETS\\tilesheet.png";
            assert_eq!(
                sdv_pak_lookup(h, key.as_ptr(), key.len(), &mut ptr, &mut len),
                0
            );
            assert_eq!(len, 13);
            assert_eq!(std::slice::from_raw_parts(ptr, len as usize), b"PNGDATA_12345");

            // Excluded file must not be in pak
            let cfg_key = "TestMod/config.json";
            assert_eq!(
                sdv_pak_lookup(h, cfg_key.as_ptr(), cfg_key.len(), &mut ptr, &mut len),
                -1
            );

            sdv_pak_close(h);
        }

        let _ = fs::remove_dir_all(&dir);
    }
}
