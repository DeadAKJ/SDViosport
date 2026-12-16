use std::collections::{HashMap, VecDeque};
use std::fs;
use std::io::Cursor;
use std::path::Path;
use std::sync::{Mutex, OnceLock};
use std::time::UNIX_EPOCH;

use symphonia::core::audio::SampleBuffer;
use symphonia::core::codecs::DecoderOptions;
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::FormatOptions;
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;

use crate::{alloc_ffi_buffer, bytes_to_str};

const MAX_AUDIO_CACHE_BYTES: usize = 24 * 1024 * 1024;

#[derive(Clone)]
struct CachedPcm {
    key: String,
    stamp: (u64, u64),
    sample_rate: i32,
    channels: i32,
    pcm: Vec<u8>,
}

struct AudioCache {
    total_bytes: usize,
    evictions: u64,
    order: VecDeque<String>,
    entries: HashMap<String, CachedPcm>,
}

impl AudioCache {
    fn new() -> Self {
        Self {
            total_bytes: 0,
            evictions: 0,
            order: VecDeque::new(),
            entries: HashMap::new(),
        }
    }

    fn get(&mut self, key: &str, stamp: (u64, u64)) -> Option<CachedPcm> {
        let entry = self.entries.get(key)?;
        if entry.stamp != stamp {
            return None;
        }
        let cloned = entry.clone();
        self.touch(key);
        Some(cloned)
    }

    fn touch(&mut self, key: &str) {
        if let Some(pos) = self.order.iter().position(|k| k == key) {
            self.order.remove(pos);
        }
        self.order.push_back(key.to_string());
    }

    fn insert(&mut self, item: CachedPcm) {
        let size = item.pcm.len();
        if size > MAX_AUDIO_CACHE_BYTES {
            return;
        }
        if let Some(old) = self.entries.remove(&item.key) {
            self.total_bytes = self.total_bytes.saturating_sub(old.pcm.len());
        }
        if let Some(pos) = self.order.iter().position(|k| k == &item.key) {
            self.order.remove(pos);
        }

        while self.total_bytes + size > MAX_AUDIO_CACHE_BYTES {
            let Some(evict_key) = self.order.pop_front() else {
                break;
            };
            if let Some(evicted) = self.entries.remove(&evict_key) {
                self.total_bytes = self.total_bytes.saturating_sub(evicted.pcm.len());
                self.evictions += 1;
            }
        }

        let key = item.key.clone();
        self.total_bytes += size;
        self.order.push_back(key.clone());
        self.entries.insert(key, item);
    }

    fn clear(&mut self) {
        self.entries.clear();
        self.order.clear();
        self.total_bytes = 0;
    }
}

static AUDIO_CACHE: OnceLock<Mutex<AudioCache>> = OnceLock::new();

fn audio_cache() -> &'static Mutex<AudioCache> {
    AUDIO_CACHE.get_or_init(|| Mutex::new(AudioCache::new()))
}

pub fn decode_audio_to_pcm16(data: &[u8], ext_hint: Option<&str>) -> Option<(Vec<u8>, i32, i32)> {
    let owned = data.to_vec();
    let cursor = Cursor::new(owned);
    let mss = MediaSourceStream::new(Box::new(cursor), Default::default());

    let mut hint = Hint::new();
    if let Some(ext) = ext_hint {
        hint.with_extension(ext);
    } else if data.starts_with(b"OggS") {
        hint.with_extension("ogg");
    } else if data.starts_with(b"RIFF") {
        hint.with_extension("wav");
    }

    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .ok()?;

    let mut format = probed.format;
    let track = format.default_track()?;
    let track_id = track.id;
    let codec_params = track.codec_params.clone();
    let mut sample_rate = codec_params.sample_rate.unwrap_or(44100) as i32;
    let mut channels = codec_params.channels.map(|c| c.count()).unwrap_or(2) as i32;

    let mut decoder = symphonia::default::get_codecs()
        .make(&codec_params, &DecoderOptions::default())
        .ok()?;

    let mut pcm_bytes: Vec<u8> = Vec::new();
    let mut sample_buf: Option<SampleBuffer<i16>> = None;

    loop {
        let packet = match format.next_packet() {
            Ok(p) => p,
            Err(SymphoniaError::IoError(ref e))
                if e.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                break;
            }
            Err(_) => break,
        };

        if packet.track_id() != track_id {
            continue;
        }

        match decoder.decode(&packet) {
            Ok(decoded) => {
                let spec = *decoded.spec();
                sample_rate = spec.rate as i32;
                channels = spec.channels.count() as i32;

                let cap = decoded.capacity() as u64;
                let sbuf = sample_buf.get_or_insert_with(|| SampleBuffer::<i16>::new(cap, spec));
                if sbuf.capacity() < decoded.frames() * spec.channels.count() {
                    *sbuf = SampleBuffer::<i16>::new(cap, spec);
                }
                sbuf.copy_interleaved_ref(decoded);
                for &sample in sbuf.samples() {
                    pcm_bytes.extend_from_slice(&sample.to_le_bytes());
                }
            }
            Err(SymphoniaError::DecodeError(_)) => continue,
            Err(_) => break,
        }
    }

    if pcm_bytes.is_empty() || sample_rate <= 0 || (channels != 1 && channels != 2) {
        return None;
    }

    Some((pcm_bytes, sample_rate, channels))
}

#[no_mangle]
pub unsafe extern "C" fn sdv_audio_decode_bytes(
    data_ptr: *const u8,
    data_len: usize,
    out_pcm: *mut *mut u8,
    out_pcm_len: *mut usize,
    out_sample_rate: *mut i32,
    out_channels: *mut i32,
) -> i32 {
    if data_ptr.is_null()
        || data_len == 0
        || out_pcm.is_null()
        || out_pcm_len.is_null()
        || out_sample_rate.is_null()
        || out_channels.is_null()
    {
        return -1;
    }

    let raw = std::slice::from_raw_parts(data_ptr, data_len);
    let Some((pcm, sr, ch)) = decode_audio_to_pcm16(raw, None) else {
        return -1;
    };
    *out_sample_rate = sr;
    *out_channels = ch;
    alloc_ffi_buffer(pcm, out_pcm, out_pcm_len)
}

#[no_mangle]
pub unsafe extern "C" fn sdv_audio_decode_file_cached(
    path_ptr: *const u8,
    path_len: usize,
    out_pcm: *mut *mut u8,
    out_pcm_len: *mut usize,
    out_sample_rate: *mut i32,
    out_channels: *mut i32,
) -> i32 {
    if out_pcm.is_null()
        || out_pcm_len.is_null()
        || out_sample_rate.is_null()
        || out_channels.is_null()
    {
        return -1;
    }
    let Some(path_str) = bytes_to_str(path_ptr, path_len) else {
        return -1;
    };
    let path = Path::new(path_str);
    let Ok(meta) = fs::metadata(path) else {
        return -1;
    };
    let mtime_secs = meta
        .modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_secs())
        .unwrap_or(0);
    let stamp = (meta.len(), mtime_secs);

    if let Ok(mut guard) = audio_cache().lock() {
        if let Some(hit) = guard.get(path_str, stamp) {
            *out_sample_rate = hit.sample_rate;
            *out_channels = hit.channels;
            return alloc_ffi_buffer(hit.pcm, out_pcm, out_pcm_len);
        }
    }

    let Ok(bytes) = fs::read(path) else {
        return -1;
    };
    let ext = path.extension().and_then(|e| e.to_str());
    let Some((pcm, sr, ch)) = decode_audio_to_pcm16(&bytes, ext) else {
        return -1;
    };

    if let Ok(mut guard) = audio_cache().lock() {
        guard.insert(CachedPcm {
            key: path_str.to_string(),
            stamp,
            sample_rate: sr,
            channels: ch,
            pcm: pcm.clone(),
        });
    }

    *out_sample_rate = sr;
    *out_channels = ch;
    alloc_ffi_buffer(pcm, out_pcm, out_pcm_len)
}

#[no_mangle]
pub unsafe extern "C" fn sdv_audio_cache_stats(
    out_entries: *mut u32,
    out_bytes: *mut u64,
    out_evictions: *mut u64,
) {
    let Ok(guard) = audio_cache().lock() else {
        return;
    };
    if !out_entries.is_null() {
        *out_entries = guard.entries.len() as u32;
    }
    if !out_bytes.is_null() {
        *out_bytes = guard.total_bytes as u64;
    }
    if !out_evictions.is_null() {
        *out_evictions = guard.evictions;
    }
}

#[no_mangle]
pub extern "C" fn sdv_audio_cache_clear() {
    if let Ok(mut guard) = audio_cache().lock() {
        guard.clear();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::sdv_native_free_buffer;

    fn make_test_wav(sample_rate: u32, samples: &[i16]) -> Vec<u8> {
        let data_bytes = (samples.len() * 2) as u32;
        let riff_size = 36 + data_bytes;
        let mut out = Vec::with_capacity(44 + data_bytes as usize);
        out.extend_from_slice(b"RIFF");
        out.extend_from_slice(&riff_size.to_le_bytes());
        out.extend_from_slice(b"WAVEfmt ");
        out.extend_from_slice(&16u32.to_le_bytes());
        out.extend_from_slice(&1u16.to_le_bytes()); // PCM
        out.extend_from_slice(&1u16.to_le_bytes()); // mono
        out.extend_from_slice(&sample_rate.to_le_bytes());
        out.extend_from_slice(&(sample_rate * 2).to_le_bytes());
        out.extend_from_slice(&2u16.to_le_bytes());
        out.extend_from_slice(&16u16.to_le_bytes());
        out.extend_from_slice(b"data");
        out.extend_from_slice(&data_bytes.to_le_bytes());
        for s in samples {
            out.extend_from_slice(&s.to_le_bytes());
        }
        out
    }

    #[test]
    fn decode_wav_and_cache_stats() {
        let samples = vec![100i16, -200, 300, -400, 500, -600];
        let wav = make_test_wav(22050, &samples);

        unsafe {
            let mut pcm_ptr: *mut u8 = std::ptr::null_mut();
            let mut pcm_len: usize = 0;
            let mut sr: i32 = 0;
            let mut ch: i32 = 0;
            assert_eq!(
                sdv_audio_decode_bytes(
                    wav.as_ptr(),
                    wav.len(),
                    &mut pcm_ptr,
                    &mut pcm_len,
                    &mut sr,
                    &mut ch
                ),
                0
            );
            assert_eq!(sr, 22050);
            assert_eq!(ch, 1);
            assert_eq!(pcm_len, samples.len() * 2);
            sdv_native_free_buffer(pcm_ptr, pcm_len);
        }

        let dir = std::env::temp_dir().join("sdv_native_audio_test");
        let _ = fs::create_dir_all(&dir);
        let path = dir.join("blip.wav");
        fs::write(&path, &wav).unwrap();
        let path_s = path.to_string_lossy();

        unsafe {
            sdv_audio_cache_clear();
            let mut pcm_ptr: *mut u8 = std::ptr::null_mut();
            let mut pcm_len: usize = 0;
            let mut sr: i32 = 0;
            let mut ch: i32 = 0;
            assert_eq!(
                sdv_audio_decode_file_cached(
                    path_s.as_ptr(),
                    path_s.len(),
                    &mut pcm_ptr,
                    &mut pcm_len,
                    &mut sr,
                    &mut ch
                ),
                0
            );
            sdv_native_free_buffer(pcm_ptr, pcm_len);

            let mut entries = 0u32;
            let mut bytes = 0u64;
            let mut evictions = 0u64;
            sdv_audio_cache_stats(&mut entries, &mut bytes, &mut evictions);
            assert_eq!(entries, 1);
            assert_eq!(bytes, (samples.len() * 2) as u64);
        }
        let _ = fs::remove_dir_all(&dir);
    }
}
