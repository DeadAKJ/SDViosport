use std::collections::HashMap;
use std::fs::{self, File};
use std::io::Write;
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, OnceLock, RwLock};

use crate::bytes_to_str;
use crate::mmap_file::MappedReadOnlyFile;

const SDVX_MAGIC: u32 = 0x5856_4453; // "SDVX"
const SDVX_VERSION: u32 = 2;
const HEADER_SIZE: usize = 64;

pub const TILE_PRESENT: u8 = 0x01;
pub const TILE_ANIMATED: u8 = 0x02;

pub const PROP_TYPE_BOOL: u8 = 0;
pub const PROP_TYPE_INT: u8 = 1;
pub const PROP_TYPE_FLOAT: u8 = 2;
pub const PROP_TYPE_STRING: u8 = 3;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct FfiTile {
    pub present: u8,
    pub sheet_idx: u8,
    pub kind_flags: u8,
    pub _pad: u8,
    pub tile_idx: u16,
    pub anim_frame_count: u16,
    pub anim_interval_ms: i32,
}

#[derive(Clone, Debug)]
enum CowPropValue {
    Bool(bool),
    Int(i32),
    Float(f32),
    Str(String),
}

#[derive(Clone, Copy, Debug)]
struct CowTile {
    sheet_idx: u8,
    kind_flags: u8,
    tile_idx: u16,
}

#[derive(Clone, Debug)]
struct LayerMeta {
    width: u16,
    height: u16,
    tiles_offset: usize,
}

struct CowOverlay {
    tiles: HashMap<(u16, u16, u16), CowTile>,
    props: HashMap<(u16, u16, u16), HashMap<String, Option<CowPropValue>>>,
}

impl CowOverlay {
    fn new() -> Self {
        Self {
            tiles: HashMap::new(),
            props: HashMap::new(),
        }
    }
}

struct MappedTileMap {
    file: MappedReadOnlyFile,
    string_count: u32,
    string_idx_offset: usize,
    string_blob_offset: usize,
    prop_count: u32,
    prop_table_offset: usize,
    anim_count: u32,
    anim_table_offset: usize,
    layers: Vec<LayerMeta>,
    layer_by_name: HashMap<String, u16>,
    cow: RwLock<CowOverlay>,
}

#[derive(Clone, Debug)]
struct BuilderProp {
    key_id: u32,
    val_type: u8,
    val_data: u32,
}

#[derive(Clone, Copy, Debug, Default)]
struct BuilderTile {
    sheet_idx: u8,
    kind_flags: u8,
    tile_idx: u16,
}

#[derive(Clone, Debug)]
struct BuilderLayer {
    name_id: u32,
    width: u16,
    height: u16,
    tiles: Vec<BuilderTile>,
    pending_props: HashMap<(u16, u16), Vec<BuilderProp>>,
}

#[derive(Clone, Debug)]
struct BuilderAnim {
    interval_ms: i32,
    frame_count: u16,
    sheet_idx: u8,
    first_tile_idx: u16,
}

struct MapBuilder {
    strings: Vec<String>,
    string_map: HashMap<String, u32>,
    sheets: Vec<u32>,
    layers: Vec<BuilderLayer>,
    anims: Vec<BuilderAnim>,
}

impl MapBuilder {
    fn new() -> Self {
        Self {
            strings: Vec::new(),
            string_map: HashMap::new(),
            sheets: Vec::new(),
            layers: Vec::new(),
            anims: Vec::new(),
        }
    }

    fn intern(&mut self, s: &str) -> u32 {
        if let Some(&id) = self.string_map.get(s) {
            return id;
        }
        let id = self.strings.len() as u32;
        self.strings.push(s.to_string());
        self.string_map.insert(s.to_string(), id);
        id
    }

    fn serialize(&self) -> Vec<u8> {
        let mut string_blob = Vec::new();
        let mut string_idx = Vec::with_capacity(self.strings.len() * 8);
        for s in &self.strings {
            let off = string_blob.len() as u32;
            let bytes = s.as_bytes();
            let len = bytes.len() as u32;
            string_blob.extend_from_slice(bytes);
            string_idx.extend_from_slice(&off.to_le_bytes());
            string_idx.extend_from_slice(&len.to_le_bytes());
        }

        let mut flat_props: Vec<BuilderProp> = Vec::new();
        let mut tile_prop_ranges: Vec<Vec<u32>> = Vec::with_capacity(self.layers.len());
        for layer in &self.layers {
            let mut ranges = vec![0u32; layer.tiles.len()];
            for ((x, y), plist) in &layer.pending_props {
                if *x >= layer.width || *y >= layer.height || plist.is_empty() {
                    continue;
                }
                let start = flat_props.len() as u32;
                let count = plist.len().min(255) as u8;
                if start <= 0x00FF_FFFF {
                    for p in plist.iter().take(count as usize) {
                        flat_props.push(p.clone());
                    }
                    let idx = (*y as usize) * (layer.width as usize) + (*x as usize);
                    ranges[idx] = ((count as u32) << 24) | (start & 0x00FF_FFFF);
                }
            }
            tile_prop_ranges.push(ranges);
        }

        let string_idx_offset = HEADER_SIZE;
        let string_blob_offset = string_idx_offset + string_idx.len();
        let prop_table_offset = align8(string_blob_offset + string_blob.len());
        let prop_table_bytes = flat_props.len() * 12;
        let anim_table_offset = align8(prop_table_offset + prop_table_bytes);
        let anim_table_bytes = self.anims.len() * 12;
        let sheet_table_offset = align8(anim_table_offset + anim_table_bytes);
        let sheet_table_bytes = self.sheets.len() * 4;
        let layer_table_offset = align8(sheet_table_offset + sheet_table_bytes);
        let layer_table_bytes = self.layers.len() * 16;

        let mut tiles_data_offset = align8(layer_table_offset + layer_table_bytes);
        let mut layer_tile_offsets = Vec::with_capacity(self.layers.len());
        for layer in &self.layers {
            layer_tile_offsets.push(tiles_data_offset);
            tiles_data_offset = align8(tiles_data_offset + layer.tiles.len() * 8);
        }

        let mut out = vec![0u8; tiles_data_offset];
        // Header (64 bytes)
        write_u32(&mut out, 0, SDVX_MAGIC);
        write_u32(&mut out, 4, SDVX_VERSION);
        write_u32(&mut out, 8, self.strings.len() as u32);
        write_u16(&mut out, 12, self.sheets.len() as u16);
        write_u16(&mut out, 14, self.layers.len() as u16);
        write_u64(&mut out, 16, string_idx_offset as u64);
        write_u64(&mut out, 24, string_blob_offset as u64);
        write_u64(&mut out, 32, prop_table_offset as u64);
        write_u64(&mut out, 40, anim_table_offset as u64);
        write_u64(&mut out, 48, layer_table_offset as u64);
        write_u32(&mut out, 56, flat_props.len() as u32);
        write_u32(&mut out, 60, self.anims.len() as u32);

        out[string_idx_offset..string_idx_offset + string_idx.len()].copy_from_slice(&string_idx);
        out[string_blob_offset..string_blob_offset + string_blob.len()].copy_from_slice(&string_blob);

        for (i, p) in flat_props.iter().enumerate() {
            let base = prop_table_offset + i * 12;
            write_u32(&mut out, base, p.key_id);
            out[base + 4] = p.val_type;
            write_u32(&mut out, base + 8, p.val_data);
        }

        for (i, a) in self.anims.iter().enumerate() {
            let base = anim_table_offset + i * 12;
            write_i32(&mut out, base, a.interval_ms);
            write_u16(&mut out, base + 4, a.frame_count);
            out[base + 6] = a.sheet_idx;
            write_u16(&mut out, base + 8, a.first_tile_idx);
        }

        for (i, &sid) in self.sheets.iter().enumerate() {
            write_u32(&mut out, sheet_table_offset + i * 4, sid);
        }

        for (i, layer) in self.layers.iter().enumerate() {
            let lbase = layer_table_offset + i * 16;
            write_u32(&mut out, lbase, layer.name_id);
            write_u16(&mut out, lbase + 4, layer.width);
            write_u16(&mut out, lbase + 6, layer.height);
            write_u64(&mut out, lbase + 8, layer_tile_offsets[i] as u64);

            let tbase = layer_tile_offsets[i];
            let ranges = &tile_prop_ranges[i];
            for (idx, t) in layer.tiles.iter().enumerate() {
                let off = tbase + idx * 8;
                out[off] = t.sheet_idx;
                out[off + 1] = t.kind_flags;
                write_u16(&mut out, off + 2, t.tile_idx);
                write_u32(&mut out, off + 4, ranges[idx]);
            }
        }

        out
    }
}

#[inline]
fn align8(v: usize) -> usize {
    (v + 7) & !7
}

#[inline]
fn write_u16(buf: &mut [u8], off: usize, v: u16) {
    buf[off..off + 2].copy_from_slice(&v.to_le_bytes());
}

#[inline]
fn write_u32(buf: &mut [u8], off: usize, v: u32) {
    buf[off..off + 4].copy_from_slice(&v.to_le_bytes());
}

#[inline]
fn write_i32(buf: &mut [u8], off: usize, v: i32) {
    buf[off..off + 4].copy_from_slice(&v.to_le_bytes());
}

#[inline]
fn write_u64(buf: &mut [u8], off: usize, v: u64) {
    buf[off..off + 8].copy_from_slice(&v.to_le_bytes());
}

#[inline]
fn read_u16(buf: &[u8], off: usize) -> Option<u16> {
    buf.get(off..off + 2).map(|s| u16::from_le_bytes([s[0], s[1]]))
}

#[inline]
fn read_u32(buf: &[u8], off: usize) -> Option<u32> {
    buf.get(off..off + 4)
        .map(|s| u32::from_le_bytes([s[0], s[1], s[2], s[3]]))
}

#[inline]
fn read_i32(buf: &[u8], off: usize) -> Option<i32> {
    buf.get(off..off + 4)
        .map(|s| i32::from_le_bytes([s[0], s[1], s[2], s[3]]))
}

#[inline]
fn read_u64(buf: &[u8], off: usize) -> Option<u64> {
    buf.get(off..off + 8)
        .map(|s| u64::from_le_bytes([s[0], s[1], s[2], s[3], s[4], s[5], s[6], s[7]]))
}

impl MappedTileMap {
    fn open(path: &Path) -> Option<Self> {
        let file = MappedReadOnlyFile::open(path).ok()?;
        let data = file.as_slice();
        if data.len() < HEADER_SIZE {
            return None;
        }
        if read_u32(data, 0)? != SDVX_MAGIC || read_u32(data, 4)? != SDVX_VERSION {
            return None;
        }

        let string_count = read_u32(data, 8)?;
        let _sheet_count = read_u16(data, 12)?;
        let layer_count = read_u16(data, 14)? as usize;
        let string_idx_offset = usize::try_from(read_u64(data, 16)?).ok()?;
        let string_blob_offset = usize::try_from(read_u64(data, 24)?).ok()?;
        let prop_table_offset = usize::try_from(read_u64(data, 32)?).ok()?;
        let anim_table_offset = usize::try_from(read_u64(data, 40)?).ok()?;
        let layer_table_offset = usize::try_from(read_u64(data, 48)?).ok()?;
        let prop_count = read_u32(data, 56)?;
        let anim_count = read_u32(data, 60)?;

        let str_idx_end = string_idx_offset.checked_add((string_count as usize).checked_mul(8)?)?;
        let prop_end = prop_table_offset.checked_add((prop_count as usize).checked_mul(12)?)?;
        let anim_end = anim_table_offset.checked_add((anim_count as usize).checked_mul(12)?)?;
        let layer_end = layer_table_offset.checked_add(layer_count.checked_mul(16)?)?;
        if str_idx_end > data.len() || prop_end > data.len() || anim_end > data.len() || layer_end > data.len() {
            return None;
        }

        let mut layers = Vec::with_capacity(layer_count);
        let mut layer_by_name = HashMap::with_capacity(layer_count);

        let string_idx_end = string_idx_offset;
        for i in 0..layer_count {
            let lbase = layer_table_offset + i * 16;
            let name_id = read_u32(data, lbase)?;
            let width = read_u16(data, lbase + 4)?;
            let height = read_u16(data, lbase + 6)?;
            let tiles_offset = usize::try_from(read_u64(data, lbase + 8)?).ok()?;
            let tile_bytes = (width as usize).checked_mul(height as usize)?.checked_mul(8)?;
            if tiles_offset.checked_add(tile_bytes)? > data.len() {
                return None;
            }
            if name_id >= string_count {
                return None;
            }
            let entry = string_idx_end + (name_id as usize) * 8;
            let off = read_u32(data, entry)? as usize;
            let len = read_u32(data, entry + 4)? as usize;
            let start = string_blob_offset.checked_add(off)?;
            let end = start.checked_add(len)?;
            let name = std::str::from_utf8(data.get(start..end)?).ok()?.to_string();
            layer_by_name.insert(name.clone(), i as u16);
            layers.push(LayerMeta {
                width,
                height,
                tiles_offset,
            });
        }

        Some(Self {
            file,
            string_count,
            string_idx_offset,
            string_blob_offset,
            prop_count,
            prop_table_offset,
            anim_count,
            anim_table_offset,
            layers,
            layer_by_name,
            cow: RwLock::new(CowOverlay::new()),
        })
    }

    #[inline]
    fn get_string(&self, id: u32) -> Option<&str> {
        if id >= self.string_count {
            return None;
        }
        let data = self.file.as_slice();
        let entry = self.string_idx_offset + (id as usize) * 8;
        let off = read_u32(data, entry)? as usize;
        let len = read_u32(data, entry + 4)? as usize;
        let start = self.string_blob_offset.checked_add(off)?;
        let end = start.checked_add(len)?;
        let bytes = data.get(start..end)?;
        std::str::from_utf8(bytes).ok()
    }

    fn get_tile(&self, layer_idx: u16, x: u16, y: u16) -> Option<FfiTile> {
        let layer = self.layers.get(layer_idx as usize)?;
        if x >= layer.width || y >= layer.height {
            return None;
        }

        if let Ok(cow) = self.cow.read() {
            if let Some(ct) = cow.tiles.get(&(layer_idx, x, y)) {
                return Some(FfiTile {
                    present: if (ct.kind_flags & TILE_PRESENT) != 0 { 1 } else { 0 },
                    sheet_idx: ct.sheet_idx,
                    kind_flags: ct.kind_flags,
                    _pad: 0,
                    tile_idx: ct.tile_idx,
                    anim_frame_count: 0,
                    anim_interval_ms: 0,
                });
            }
        }

        let data = self.file.as_slice();
        let idx = (y as usize) * (layer.width as usize) + (x as usize);
        let off = layer.tiles_offset + idx * 8;
        let sheet_idx = *data.get(off)?;
        let kind_flags = *data.get(off + 1)?;
        let tile_idx = read_u16(data, off + 2)?;
        let present = if (kind_flags & TILE_PRESENT) != 0 { 1 } else { 0 };

        if (kind_flags & TILE_ANIMATED) != 0 && (tile_idx as u32) < self.anim_count {
            let abase = self.anim_table_offset + (tile_idx as usize) * 12;
            let interval_ms = read_i32(data, abase).unwrap_or(0);
            let frame_count = read_u16(data, abase + 4).unwrap_or(0);
            let anim_sheet = *data.get(abase + 6).unwrap_or(&sheet_idx);
            let first_idx = read_u16(data, abase + 8).unwrap_or(0);
            return Some(FfiTile {
                present,
                sheet_idx: anim_sheet,
                kind_flags,
                _pad: 0,
                tile_idx: first_idx,
                anim_frame_count: frame_count,
                anim_interval_ms: interval_ms,
            });
        }

        Some(FfiTile {
            present,
            sheet_idx,
            kind_flags,
            _pad: 0,
            tile_idx,
            anim_frame_count: 0,
            anim_interval_ms: 0,
        })
    }

    fn get_prop(&self, layer_idx: u16, x: u16, y: u16, key: &str, out_buf: &mut [u8]) -> Option<(u8, usize)> {
        if let Ok(cow) = self.cow.read() {
            if let Some(map) = cow.props.get(&(layer_idx, x, y)) {
                if let Some(val_opt) = map.get(key) {
                    return match val_opt {
                        None => None,
                        Some(v) => write_cow_prop(v, out_buf),
                    };
                }
            }
        }

        let layer = self.layers.get(layer_idx as usize)?;
        if x >= layer.width || y >= layer.height {
            return None;
        }
        let data = self.file.as_slice();
        let idx = (y as usize) * (layer.width as usize) + (x as usize);
        let prop_range = read_u32(data, layer.tiles_offset + idx * 8 + 4)?;
        let count = (prop_range >> 24) as usize;
        if count == 0 {
            return None;
        }
        let start = (prop_range & 0x00FF_FFFF) as usize;
        if start.saturating_add(count) > self.prop_count as usize {
            return None;
        }

        for i in 0..count {
            let pbase = self.prop_table_offset + (start + i) * 12;
            let key_id = read_u32(data, pbase)?;
            if self.get_string(key_id) == Some(key) {
                let val_type = *data.get(pbase + 4)?;
                let val_data = read_u32(data, pbase + 8)?;
                return match val_type {
                    PROP_TYPE_BOOL => {
                        if out_buf.is_empty() {
                            return None;
                        }
                        out_buf[0] = if val_data != 0 { 1 } else { 0 };
                        Some((PROP_TYPE_BOOL, 1))
                    }
                    PROP_TYPE_INT | PROP_TYPE_FLOAT => {
                        if out_buf.len() < 4 {
                            return None;
                        }
                        out_buf[..4].copy_from_slice(&val_data.to_le_bytes());
                        Some((val_type, 4))
                    }
                    PROP_TYPE_STRING => {
                        let s = self.get_string(val_data)?;
                        let sb = s.as_bytes();
                        let copy_len = sb.len().min(out_buf.len());
                        out_buf[..copy_len].copy_from_slice(&sb[..copy_len]);
                        Some((PROP_TYPE_STRING, sb.len()))
                    }
                    _ => None,
                };
            }
        }
        None
    }
}

fn write_cow_prop(v: &CowPropValue, out_buf: &mut [u8]) -> Option<(u8, usize)> {
    match v {
        CowPropValue::Bool(b) => {
            if out_buf.is_empty() {
                return None;
            }
            out_buf[0] = if *b { 1 } else { 0 };
            Some((PROP_TYPE_BOOL, 1))
        }
        CowPropValue::Int(i) => {
            if out_buf.len() < 4 {
                return None;
            }
            out_buf[..4].copy_from_slice(&i.to_le_bytes());
            Some((PROP_TYPE_INT, 4))
        }
        CowPropValue::Float(f) => {
            if out_buf.len() < 4 {
                return None;
            }
            out_buf[..4].copy_from_slice(&f.to_bits().to_le_bytes());
            Some((PROP_TYPE_FLOAT, 4))
        }
        CowPropValue::Str(s) => {
            let sb = s.as_bytes();
            let copy_len = sb.len().min(out_buf.len());
            out_buf[..copy_len].copy_from_slice(&sb[..copy_len]);
            Some((PROP_TYPE_STRING, sb.len()))
        }
    }
}

struct Registry<T> {
    next_id: u64,
    items: HashMap<u64, T>,
}

impl<T> Registry<T> {
    fn new() -> Self {
        Self {
            next_id: 1,
            items: HashMap::new(),
        }
    }

    fn insert(&mut self, val: T) -> u64 {
        let id = self.next_id;
        self.next_id = self.next_id.wrapping_add(1).max(1);
        self.items.insert(id, val);
        id
    }
}

static BUILDERS: OnceLock<Mutex<Registry<MapBuilder>>> = OnceLock::new();
static MAPS: OnceLock<RwLock<Registry<MappedTileMap>>> = OnceLock::new();
static TOTAL_COW_MUTATIONS: AtomicU64 = AtomicU64::new(0);

fn builders() -> &'static Mutex<Registry<MapBuilder>> {
    BUILDERS.get_or_init(|| Mutex::new(Registry::new()))
}

fn maps() -> &'static RwLock<Registry<MappedTileMap>> {
    MAPS.get_or_init(|| RwLock::new(Registry::new()))
}

#[no_mangle]
pub extern "C" fn sdv_map_builder_new() -> u64 {
    let Ok(mut guard) = builders().lock() else {
        return 0;
    };
    guard.insert(MapBuilder::new())
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_builder_add_sheet(
    builder: u64,
    name_ptr: *const u8,
    name_len: usize,
) -> i32 {
    let Some(name) = bytes_to_str(name_ptr, name_len) else {
        return -1;
    };
    let Ok(mut guard) = builders().lock() else {
        return -1;
    };
    let Some(b) = guard.items.get_mut(&builder) else {
        return -1;
    };
    let sid = b.intern(name);
    let idx = b.sheets.len() as i32;
    b.sheets.push(sid);
    idx
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_builder_add_layer(
    builder: u64,
    name_ptr: *const u8,
    name_len: usize,
    width: u16,
    height: u16,
) -> i32 {
    let Some(name) = bytes_to_str(name_ptr, name_len) else {
        return -1;
    };
    let Ok(mut guard) = builders().lock() else {
        return -1;
    };
    let Some(b) = guard.items.get_mut(&builder) else {
        return -1;
    };
    let count = (width as usize).saturating_mul(height as usize);
    if count > 4_000_000 {
        return -1;
    }
    let name_id = b.intern(name);
    let idx = b.layers.len() as i32;
    b.layers.push(BuilderLayer {
        name_id,
        width,
        height,
        tiles: vec![BuilderTile::default(); count],
        pending_props: HashMap::new(),
    });
    idx
}

#[no_mangle]
pub extern "C" fn sdv_map_builder_set_tile(
    builder: u64,
    layer_idx: u16,
    x: u16,
    y: u16,
    sheet_idx: u8,
    tile_idx: u16,
    kind_flags: u8,
) -> i32 {
    let Ok(mut guard) = builders().lock() else {
        return -1;
    };
    let Some(b) = guard.items.get_mut(&builder) else {
        return -1;
    };
    let Some(layer) = b.layers.get_mut(layer_idx as usize) else {
        return -1;
    };
    if x >= layer.width || y >= layer.height {
        return -1;
    }
    let idx = (y as usize) * (layer.width as usize) + (x as usize);
    layer.tiles[idx].sheet_idx = sheet_idx;
    layer.tiles[idx].tile_idx = tile_idx;
    layer.tiles[idx].kind_flags = kind_flags | TILE_PRESENT;
    0
}

#[no_mangle]
pub extern "C" fn sdv_map_builder_set_animated_tile(
    builder: u64,
    layer_idx: u16,
    x: u16,
    y: u16,
    sheet_idx: u8,
    first_tile_idx: u16,
    frame_count: u16,
    interval_ms: i32,
    kind_flags: u8,
) -> i32 {
    let Ok(mut guard) = builders().lock() else {
        return -1;
    };
    let Some(b) = guard.items.get_mut(&builder) else {
        return -1;
    };
    let anim_idx = b.anims.len();
    if anim_idx > u16::MAX as usize {
        return -1;
    }
    b.anims.push(BuilderAnim {
        interval_ms,
        frame_count,
        sheet_idx,
        first_tile_idx,
    });
    let Some(layer) = b.layers.get_mut(layer_idx as usize) else {
        return -1;
    };
    if x >= layer.width || y >= layer.height {
        return -1;
    }
    let idx = (y as usize) * (layer.width as usize) + (x as usize);
    layer.tiles[idx].sheet_idx = sheet_idx;
    layer.tiles[idx].tile_idx = anim_idx as u16;
    layer.tiles[idx].kind_flags = kind_flags | TILE_PRESENT | TILE_ANIMATED;
    0
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_builder_add_tile_prop(
    builder: u64,
    layer_idx: u16,
    x: u16,
    y: u16,
    key_ptr: *const u8,
    key_len: usize,
    val_type: u8,
    val_ptr: *const u8,
    val_len: usize,
) -> i32 {
    let Some(key) = bytes_to_str(key_ptr, key_len) else {
        return -1;
    };
    let Ok(mut guard) = builders().lock() else {
        return -1;
    };
    let Some(b) = guard.items.get_mut(&builder) else {
        return -1;
    };

    let val_data = match val_type {
        PROP_TYPE_BOOL => {
            if val_ptr.is_null() || val_len == 0 {
                0
            } else if *val_ptr != 0 {
                1
            } else {
                0
            }
        }
        PROP_TYPE_INT | PROP_TYPE_FLOAT => {
            if val_ptr.is_null() || val_len < 4 {
                return -1;
            }
            let s = std::slice::from_raw_parts(val_ptr, 4);
            u32::from_le_bytes([s[0], s[1], s[2], s[3]])
        }
        PROP_TYPE_STRING => {
            let s = if val_ptr.is_null() || val_len == 0 {
                ""
            } else {
                match bytes_to_str(val_ptr, val_len) {
                    Some(v) => v,
                    None => return -1,
                }
            };
            b.intern(s)
        }
        _ => return -1,
    };

    let key_id = b.intern(key);
    let Some(layer) = b.layers.get_mut(layer_idx as usize) else {
        return -1;
    };
    if x >= layer.width || y >= layer.height {
        return -1;
    }
    layer
        .pending_props
        .entry((x, y))
        .or_default()
        .push(BuilderProp {
            key_id,
            val_type,
            val_data,
        });
    0
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_builder_finish_to_file(
    builder: u64,
    out_path_ptr: *const u8,
    out_path_len: usize,
) -> i32 {
    let Some(path_str) = bytes_to_str(out_path_ptr, out_path_len) else {
        return -1;
    };
    let b = {
        let Ok(mut guard) = builders().lock() else {
            return -1;
        };
        guard.items.remove(&builder)
    };
    let Some(b) = b else {
        return -1;
    };

    let bytes = b.serialize();
    let dest = Path::new(path_str);
    if let Some(parent) = dest.parent() {
        let _ = fs::create_dir_all(parent);
    }
    let tmp = dest.with_extension("sdvx.tmp");
    match File::create(&tmp).and_then(|mut f| {
        f.write_all(&bytes)?;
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
pub extern "C" fn sdv_map_builder_free(builder: u64) {
    if let Ok(mut guard) = builders().lock() {
        guard.items.remove(&builder);
    }
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_open(path_ptr: *const u8, path_len: usize) -> u64 {
    let Some(path_str) = bytes_to_str(path_ptr, path_len) else {
        return 0;
    };
    let Some(map) = MappedTileMap::open(Path::new(path_str)) else {
        return 0;
    };
    let Ok(mut guard) = maps().write() else {
        return 0;
    };
    guard.insert(map)
}

#[no_mangle]
pub extern "C" fn sdv_map_close(handle: u64) {
    if handle == 0 {
        return;
    }
    if let Ok(mut guard) = maps().write() {
        guard.items.remove(&handle);
    }
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_get_layer_index(
    handle: u64,
    name_ptr: *const u8,
    name_len: usize,
) -> i32 {
    let Some(name) = bytes_to_str(name_ptr, name_len) else {
        return -1;
    };
    let Ok(guard) = maps().read() else {
        return -1;
    };
    let Some(map) = guard.items.get(&handle) else {
        return -1;
    };
    map.layer_by_name
        .get(name)
        .map(|&idx| idx as i32)
        .unwrap_or(-1)
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_get_tile(
    handle: u64,
    layer_idx: u16,
    x: u16,
    y: u16,
    out_tile: *mut FfiTile,
) -> i32 {
    if out_tile.is_null() {
        return -1;
    }
    let Ok(guard) = maps().read() else {
        return -1;
    };
    let Some(map) = guard.items.get(&handle) else {
        return -1;
    };
    match map.get_tile(layer_idx, x, y) {
        Some(t) => {
            *out_tile = t;
            0
        }
        None => -1,
    }
}

#[no_mangle]
pub extern "C" fn sdv_map_set_tile_cow(
    handle: u64,
    layer_idx: u16,
    x: u16,
    y: u16,
    sheet_idx: u8,
    tile_idx: u16,
    kind_flags: u8,
) -> i32 {
    let Ok(guard) = maps().read() else {
        return -1;
    };
    let Some(map) = guard.items.get(&handle) else {
        return -1;
    };
    let Ok(mut cow) = map.cow.write() else {
        return -1;
    };
    cow.tiles.insert(
        (layer_idx, x, y),
        CowTile {
            sheet_idx,
            kind_flags,
            tile_idx,
        },
    );
    TOTAL_COW_MUTATIONS.fetch_add(1, Ordering::Relaxed);
    0
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_get_prop(
    handle: u64,
    layer_idx: u16,
    x: u16,
    y: u16,
    key_ptr: *const u8,
    key_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
    out_type: *mut u8,
) -> i32 {
    if out_buf.is_null() || out_type.is_null() || out_cap == 0 {
        return -1;
    }
    let Some(key) = bytes_to_str(key_ptr, key_len) else {
        return -1;
    };
    let Ok(guard) = maps().read() else {
        return -1;
    };
    let Some(map) = guard.items.get(&handle) else {
        return -1;
    };
    let slice = std::slice::from_raw_parts_mut(out_buf, out_cap);
    match map.get_prop(layer_idx, x, y, key, slice) {
        Some((t, len)) => {
            *out_type = t;
            len as i32
        }
        None => -1,
    }
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_set_prop_cow(
    handle: u64,
    layer_idx: u16,
    x: u16,
    y: u16,
    key_ptr: *const u8,
    key_len: usize,
    val_type: u8,
    val_ptr: *const u8,
    val_len: usize,
) -> i32 {
    let Some(key) = bytes_to_str(key_ptr, key_len) else {
        return -1;
    };
    let Ok(guard) = maps().read() else {
        return -1;
    };
    let Some(map) = guard.items.get(&handle) else {
        return -1;
    };

    let val_opt = if val_type == 255 {
        None
    } else {
        match val_type {
            PROP_TYPE_BOOL => {
                let b = !val_ptr.is_null() && val_len > 0 && *val_ptr != 0;
                Some(CowPropValue::Bool(b))
            }
            PROP_TYPE_INT => {
                if val_ptr.is_null() || val_len < 4 {
                    return -1;
                }
                let s = std::slice::from_raw_parts(val_ptr, 4);
                Some(CowPropValue::Int(i32::from_le_bytes([s[0], s[1], s[2], s[3]])))
            }
            PROP_TYPE_FLOAT => {
                if val_ptr.is_null() || val_len < 4 {
                    return -1;
                }
                let s = std::slice::from_raw_parts(val_ptr, 4);
                Some(CowPropValue::Float(f32::from_le_bytes([s[0], s[1], s[2], s[3]])))
            }
            PROP_TYPE_STRING => {
                let s = if val_ptr.is_null() || val_len == 0 {
                    String::new()
                } else {
                    match bytes_to_str(val_ptr, val_len) {
                        Some(v) => v.to_string(),
                        None => return -1,
                    }
                };
                Some(CowPropValue::Str(s))
            }
            _ => return -1,
        }
    };

    let Ok(mut cow) = map.cow.write() else {
        return -1;
    };
    cow.props
        .entry((layer_idx, x, y))
        .or_default()
        .insert(key.to_string(), val_opt);
    TOTAL_COW_MUTATIONS.fetch_add(1, Ordering::Relaxed);
    0
}

#[no_mangle]
pub unsafe extern "C" fn sdv_map_stats(
    out_maps: *mut u32,
    out_mmap_bytes: *mut u64,
    out_cow_entries: *mut u64,
) {
    let Ok(guard) = maps().read() else {
        return;
    };
    let count = guard.items.len() as u32;
    let total_bytes: u64 = guard.items.values().map(|m| m.file.len() as u64).sum();
    let cow_count = TOTAL_COW_MUTATIONS.load(Ordering::Relaxed);
    if !out_maps.is_null() {
        *out_maps = count;
    }
    if !out_mmap_bytes.is_null() {
        *out_mmap_bytes = total_bytes;
    }
    if !out_cow_entries.is_null() {
        *out_cow_entries = cow_count;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tilemap_build_mmap_and_cow_roundtrip() {
        let dir = std::env::temp_dir().join("sdv_native_tilemap_test");
        let _ = fs::create_dir_all(&dir);
        let path = dir.join("test.sdvx");
        let path_bytes = path.to_string_lossy();

        unsafe {
            let b = sdv_map_builder_new();
            assert_ne!(b, 0);
            let s0 = sdv_map_builder_add_sheet(b, b"spring_outdoorsTileSheet".as_ptr(), 24);
            assert_eq!(s0, 0);
            let l0 = sdv_map_builder_add_layer(b, b"Back".as_ptr(), 4, 8, 8);
            assert_eq!(l0, 0);

            assert_eq!(sdv_map_builder_set_tile(b, 0, 3, 4, 0, 142, 0), 0);
            assert_eq!(
                sdv_map_builder_add_tile_prop(
                    b,
                    0,
                    3,
                    4,
                    b"Diggable".as_ptr(),
                    8,
                    PROP_TYPE_STRING,
                    b"T".as_ptr(),
                    1
                ),
                0
            );

            assert_eq!(
                sdv_map_builder_finish_to_file(b, path_bytes.as_ptr(), path_bytes.len()),
                0
            );

            let h = sdv_map_open(path_bytes.as_ptr(), path_bytes.len());
            assert_ne!(h, 0);
            assert_eq!(sdv_map_get_layer_index(h, b"Back".as_ptr(), 4), 0);

            let mut tile = FfiTile::default();
            assert_eq!(sdv_map_get_tile(h, 0, 3, 4, &mut tile), 0);
            assert_eq!(tile.present, 1);
            assert_eq!(tile.tile_idx, 142);

            let mut buf = [0u8; 64];
            let mut ptype = 0u8;
            let plen = sdv_map_get_prop(
                h,
                0,
                3,
                4,
                b"Diggable".as_ptr(),
                8,
                buf.as_mut_ptr(),
                buf.len(),
                &mut ptype,
            );
            assert_eq!(plen, 1);
            assert_eq!(ptype, PROP_TYPE_STRING);
            assert_eq!(buf[0], b'T');

            // CoW mutation must override read-only mmap view cleanly
            assert_eq!(sdv_map_set_tile_cow(h, 0, 3, 4, 0, 999, TILE_PRESENT), 0);
            assert_eq!(sdv_map_get_tile(h, 0, 3, 4, &mut tile), 0);
            assert_eq!(tile.tile_idx, 999);

            assert_eq!(
                sdv_map_set_prop_cow(
                    h,
                    0,
                    3,
                    4,
                    b"Diggable".as_ptr(),
                    8,
                    PROP_TYPE_STRING,
                    b"F".as_ptr(),
                    1
                ),
                0
            );
            let plen2 = sdv_map_get_prop(
                h,
                0,
                3,
                4,
                b"Diggable".as_ptr(),
                8,
                buf.as_mut_ptr(),
                buf.len(),
                &mut ptype,
            );
            assert_eq!(plen2, 1);
            assert_eq!(buf[0], b'F');

            sdv_map_close(h);
        }
        let _ = fs::remove_dir_all(&dir);
    }
}
