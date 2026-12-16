use std::collections::HashSet;
use std::fs;
use std::io::Cursor;
use std::path::Path;
use std::sync::OnceLock;

use quick_xml::events::Event;
use quick_xml::{Reader, Writer};

use crate::{alloc_ffi_buffer, bytes_to_str};

const SDVQ_MAGIC: u32 = 0x5156_4453; // "SDVQ"
const SDVQ_VERSION: u32 = 1;

static VANILLA_MONSTERS: OnceLock<HashSet<&'static str>> = OnceLock::new();

fn vanilla_monsters() -> &'static HashSet<&'static str> {
    VANILLA_MONSTERS.get_or_init(|| {
        [
            "Bat",
            "BigSlime",
            "BlueSquid",
            "Bug",
            "DinoMonster",
            "Duggy",
            "DustSpirit",
            "DwarvishSentry",
            "Fly",
            "Ghost",
            "GreenSlime",
            "Grub",
            "HotHead",
            "LavaCrab",
            "LavaLurk",
            "Leaper",
            "MetalHead",
            "Monster",
            "Mummy",
            "PepperRex",
            "RockCrab",
            "RockGolem",
            "Serpent",
            "ShadowBrute",
            "ShadowGirl",
            "ShadowGuy",
            "ShadowShaman",
            "Shooter",
            "Skeleton",
            "Spider",
            "Spiker",
            "SquidKid",
        ]
        .into_iter()
        .collect()
    })
}

fn json_escape(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c => out.push(c),
        }
    }
    out
}

#[no_mangle]
pub unsafe extern "C" fn sdv_xml_read_save_summary(
    path_ptr: *const u8,
    path_len: usize,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut usize,
) -> i32 {
    let Some(path_str) = bytes_to_str(path_ptr, path_len) else {
        return -1;
    };
    let Ok(bytes) = fs::read(Path::new(path_str)) else {
        return -1;
    };

    let mut reader = Reader::from_reader(bytes.as_slice());
    reader.config_mut().trim_text(true);

    let mut stack: Vec<String> = Vec::with_capacity(16);
    let mut name = String::new();
    let mut farm_name = String::new();
    let mut season = String::new();
    let mut money = String::new();
    let mut day = String::new();
    let mut year = String::new();
    let mut days_played = String::new();

    let mut buf = Vec::with_capacity(1024);
    loop {
        match reader.read_event_into(&mut buf) {
            Ok(Event::Start(e)) => {
                let tag = String::from_utf8_lossy(e.name().as_ref()).to_string();
                stack.push(tag);
            }
            Ok(Event::End(_)) => {
                stack.pop();
            }
            Ok(Event::Text(t)) => {
                let text = match t.unescape() {
                    Ok(v) => v.into_owned(),
                    Err(_) => String::new(),
                };
                if let Some(cur) = stack.last().map(|s| s.as_str()) {
                    let parent = if stack.len() >= 2 {
                        stack[stack.len() - 2].as_str()
                    } else {
                        ""
                    };
                    match (parent, cur) {
                        ("Farmer" | "player", "name") if name.is_empty() => name = text,
                        ("Farmer" | "player", "farmName") if farm_name.is_empty() => farm_name = text,
                        ("Farmer" | "player", "money") if money.is_empty() => money = text,
                        ("SaveGame" | "Farmer", "currentSeason") if season.is_empty() => {
                            season = text
                        }
                        ("SaveGame" | "Farmer", "dayOfMonth") if day.is_empty() => day = text,
                        ("SaveGame" | "Farmer", "year") if year.is_empty() => year = text,
                        ("SaveGame" | "Farmer" | "player", "daysPlayed")
                            if days_played.is_empty() =>
                        {
                            days_played = text
                        }
                        _ => {}
                    }
                }
            }
            Ok(Event::Eof) => break,
            Err(_) => return -1,
            _ => {}
        }
        buf.clear();
    }

    let json = format!(
        "{{\"name\":\"{}\",\"farmName\":\"{}\",\"season\":\"{}\",\"day\":\"{}\",\"year\":\"{}\",\"money\":\"{}\",\"daysPlayed\":\"{}\"}}",
        json_escape(&name),
        json_escape(&farm_name),
        json_escape(&season),
        json_escape(&day),
        json_escape(&year),
        json_escape(&money),
        json_escape(&days_played),
    );
    alloc_ffi_buffer(json.into_bytes(), out_json_ptr, out_json_len)
}

#[no_mangle]
pub unsafe extern "C" fn sdv_xml_sanitize_monsters(
    in_ptr: *const u8,
    in_len: usize,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
    out_removed_count: *mut u32,
) -> i32 {
    if in_ptr.is_null() || in_len == 0 || out_ptr.is_null() || out_len.is_null() {
        return -1;
    }

    let input = std::slice::from_raw_parts(in_ptr, in_len);
    let mut reader = Reader::from_reader(input);
    let mut writer = Writer::new(Cursor::new(Vec::with_capacity(in_len)));

    let mut stack: Vec<String> = Vec::with_capacity(16);
    let mut skip_depth: usize = 0;
    let mut removed: u32 = 0;
    let mut buf = Vec::with_capacity(4096);

    loop {
        match reader.read_event_into(&mut buf) {
            Ok(Event::Start(e)) => {
                if skip_depth > 0 {
                    skip_depth += 1;
                } else {
                    let tag = String::from_utf8_lossy(e.name().as_ref()).to_string();
                    let in_characters = stack.last().map(|s| s.as_str()) == Some("characters");
                    if in_characters && tag == "NPC" && is_non_vanilla_monster(&e) {
                        skip_depth = 1;
                        removed += 1;
                    } else {
                        stack.push(tag);
                        if writer.write_event(Event::Start(e)).is_err() {
                            return -1;
                        }
                    }
                }
            }
            Ok(Event::Empty(e)) => {
                if skip_depth == 0 {
                    let is_npc = e.name().as_ref() == b"NPC";
                    let in_characters = stack.last().map(|s| s.as_str()) == Some("characters");
                    if in_characters && is_npc && is_non_vanilla_monster(&e) {
                        removed += 1;
                    } else if writer.write_event(Event::Empty(e)).is_err() {
                        return -1;
                    }
                }
            }
            Ok(Event::End(e)) => {
                if skip_depth > 0 {
                    skip_depth -= 1;
                } else {
                    stack.pop();
                    if writer.write_event(Event::End(e)).is_err() {
                        return -1;
                    }
                }
            }
            Ok(Event::Eof) => break,
            Ok(ev) => {
                if skip_depth == 0 && writer.write_event(ev).is_err() {
                    return -1;
                }
            }
            Err(_) => return -1,
        }
        buf.clear();
    }

    if !out_removed_count.is_null() {
        *out_removed_count = removed;
    }
    let out_vec = writer.into_inner().into_inner();
    alloc_ffi_buffer(out_vec, out_ptr, out_len)
}

fn is_non_vanilla_monster(e: &quick_xml::events::BytesStart<'_>) -> bool {
    for attr in e.attributes().flatten() {
        let key = attr.key.as_ref();
        if key == b"xsi:type" || key.ends_with(b":type") {
            let val = String::from_utf8_lossy(&attr.value);
            if let Some(monster_name) = val.strip_prefix("StardewValley.Monsters.") {
                return !vanilla_monsters().contains(monster_name);
            }
            if val.contains("Monster") && !vanilla_monsters().contains(val.as_ref()) {
                return true;
            }
        }
    }
    false
}

/// Encodes a fast binary QuickSave checkpoint (`SDVQ` v1) from UTF-8 JSON payload + optional metadata.
#[no_mangle]
pub unsafe extern "C" fn sdv_quicksave_encode(
    json_ptr: *const u8,
    json_len: usize,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    if json_ptr.is_null() || json_len == 0 {
        return -1;
    }
    let payload = std::slice::from_raw_parts(json_ptr, json_len);
    let mut out = Vec::with_capacity(16 + payload.len());
    out.extend_from_slice(&SDVQ_MAGIC.to_le_bytes());
    out.extend_from_slice(&SDVQ_VERSION.to_le_bytes());
    out.extend_from_slice(&(payload.len() as u32).to_le_bytes());
    let checksum = crate::sdvpak::fnv1a_64(payload) as u32;
    out.extend_from_slice(&checksum.to_le_bytes());
    out.extend_from_slice(payload);
    alloc_ffi_buffer(out, out_ptr, out_len)
}

#[no_mangle]
pub unsafe extern "C" fn sdv_quicksave_decode(
    bin_ptr: *const u8,
    bin_len: usize,
    out_json_ptr: *mut *mut u8,
    out_json_len: *mut usize,
) -> i32 {
    if bin_ptr.is_null() || bin_len < 16 {
        return -1;
    }
    let raw = std::slice::from_raw_parts(bin_ptr, bin_len);
    let magic = u32::from_le_bytes([raw[0], raw[1], raw[2], raw[3]]);
    let version = u32::from_le_bytes([raw[4], raw[5], raw[6], raw[7]]);
    let len = u32::from_le_bytes([raw[8], raw[9], raw[10], raw[11]]) as usize;
    let checksum = u32::from_le_bytes([raw[12], raw[13], raw[14], raw[15]]);
    if magic != SDVQ_MAGIC || version != SDVQ_VERSION || 16 + len != bin_len {
        return -1;
    }
    let payload = &raw[16..16 + len];
    if (crate::sdvpak::fnv1a_64(payload) as u32) != checksum {
        return -1;
    }
    alloc_ffi_buffer(payload.to_vec(), out_json_ptr, out_json_len)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::sdv_native_free_buffer;

    #[test]
    fn sanitize_monsters_strips_custom_and_keeps_vanilla() {
        let xml = br#"<?xml version="1.0" encoding="utf-8"?><SaveGame><locations><GameLocation><characters><NPC xsi:type="StardewValley.Monsters.GreenSlime"><name>Slime</name></NPC><NPC xsi:type="RidgesideVillage.CustomMonster"><name>Custom</name></NPC></characters></GameLocation></locations></SaveGame>"#;

        unsafe {
            let mut out_ptr: *mut u8 = std::ptr::null_mut();
            let mut out_len: usize = 0;
            let mut removed: u32 = 0;
            assert_eq!(
                sdv_xml_sanitize_monsters(
                    xml.as_ptr(),
                    xml.len(),
                    &mut out_ptr,
                    &mut out_len,
                    &mut removed
                ),
                0
            );
            assert_eq!(removed, 1);
            let sanitized =
                std::str::from_utf8(std::slice::from_raw_parts(out_ptr, out_len)).unwrap();
            assert!(sanitized.contains("GreenSlime"));
            assert!(!sanitized.contains("RidgesideVillage.CustomMonster"));
            sdv_native_free_buffer(out_ptr, out_len);
        }
    }

    #[test]
    fn quicksave_binary_and_summary_roundtrip() {
        let dir = std::env::temp_dir().join("sdv_native_xml_test");
        let _ = fs::create_dir_all(&dir);
        let save_info = dir.join("SaveGameInfo");
        fs::write(
            &save_info,
            br#"<Farmer><name>Alex</name><farmName>Oak</farmName><money>1500</money><currentSeason>spring</currentSeason><dayOfMonth>12</dayOfMonth><year>2</year><daysPlayed>40</daysPlayed></Farmer>"#,
        )
        .unwrap();
        let path_s = save_info.to_string_lossy();

        unsafe {
            let mut json_ptr: *mut u8 = std::ptr::null_mut();
            let mut json_len: usize = 0;
            assert_eq!(
                sdv_xml_read_save_summary(
                    path_s.as_ptr(),
                    path_s.len(),
                    &mut json_ptr,
                    &mut json_len
                ),
                0
            );
            let summary =
                std::str::from_utf8(std::slice::from_raw_parts(json_ptr, json_len)).unwrap();
            assert!(summary.contains("\"name\":\"Alex\""));
            assert!(summary.contains("\"farmName\":\"Oak\""));
            assert!(summary.contains("\"money\":\"1500\""));
            sdv_native_free_buffer(json_ptr, json_len);

            let payload = br#"{"LocationName":"Mine","TimeOfDay":1230}"#;
            let mut bin_ptr: *mut u8 = std::ptr::null_mut();
            let mut bin_len: usize = 0;
            assert_eq!(
                sdv_quicksave_encode(payload.as_ptr(), payload.len(), &mut bin_ptr, &mut bin_len),
                0
            );
            let mut dec_ptr: *mut u8 = std::ptr::null_mut();
            let mut dec_len: usize = 0;
            assert_eq!(
                sdv_quicksave_decode(bin_ptr, bin_len, &mut dec_ptr, &mut dec_len),
                0
            );
            assert_eq!(std::slice::from_raw_parts(dec_ptr, dec_len), payload);
            sdv_native_free_buffer(bin_ptr, bin_len);
            sdv_native_free_buffer(dec_ptr, dec_len);
        }

        let _ = fs::remove_dir_all(&dir);
    }
}
