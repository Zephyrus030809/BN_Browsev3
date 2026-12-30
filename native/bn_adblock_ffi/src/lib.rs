//! C-ABI wrapper around `brave/adblock-rust` (`adblock` v0.14) for `BN_Browse`.
//!
//! Design invariants:
//! 1. `single-thread` feature is disabled and `Engine` + `BnEngineHandle` are statically verified
//!    `Send + Sync` at compile time so concurrent reads from UI / background threads are thread-safe.
//! 2. Every Rust heap allocation exposed across FFI has an explicit Rust-side `extern "C"` free
//!    function (`bn_adblock_free_buffer`, `bn_adblock_free_string`, `bn_adblock_free_network_result`,
//!    `bn_adblock_free_cosmetic_result`, `bn_adblock_engine_destroy`).
//! 3. Common network-allow hot path allocates 0 FFI output buffers (`matched == 0`, null pointers).
//! 4. Binary blob (`BNAB` v1, 32-byte header -> 8-byte aligned FlatBuffer payload) embeds both
//!    `Engine::serialize()` FlatBuffer `.dat` data and assembled uBO redirect/scriptlet resources,
//!    and reloads in-place via `Engine::deserialize_from_owner` without re-parsing text rules.

use std::collections::{HashMap, HashSet};
use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::path::Path;
use std::ptr;
use std::slice;
use std::time::Duration;

use adblock::Engine;
use adblock::cosmetic_filter_cache::ProceduralOrActionFilter;
use adblock::engine::RegexDiscardPolicy;
use adblock::lists::{FilterFormat, FilterSet, ParseOptions, RuleTypes};
use adblock::request::Request;
use adblock::resources::resource_assembler::assemble_web_accessible_resources;
use adblock::resources::{MimeType, PermissionMask, Resource, ResourceType};
use base64::{Engine as _, prelude::BASE64_STANDARD};

pub const BN_ADBLOCK_ABI_VERSION: u32 = 1;

const BLOB_MAGIC: [u8; 8] = *b"BNAB\x01\x00\x00\x00";
const BLOB_HEADER_LEN: usize = 32; // 32 bytes keeps the embedded FlatBuffer payload 8-byte aligned.

pub struct BnEngineHandle {
    engine: Engine,
    approx_network_rules: u32,
    approx_cosmetic_rules: u32,
}

// Compile-time verification that `single-thread` is disabled and `Engine` + `BnEngineHandle` are `Send + Sync`.
const _: () = {
    const fn assert_send_sync<T: Send + Sync>() {}
    assert_send_sync::<Engine>();
    assert_send_sync::<BnEngineHandle>();
};

#[repr(C)]
#[derive(Debug, Default)]
pub struct BnByteBuffer {
    pub ptr: *mut u8,
    pub len: usize,
    pub cap: usize,
}

#[repr(C)]
#[derive(Debug)]
pub struct BnFilterListInput {
    pub text_ptr: *const u8,
    pub text_len: usize,
    /// `0` = Standard Adblock/uBO syntax, `1` = Hosts syntax (`0.0.0.0 domain.com`).
    pub format: u8,
    /// `PermissionMask` bits (`0xFF` for trusted lists supporting privileged scriptlets, `0` default).
    pub permissions: u8,
}

#[repr(C)]
#[derive(Debug, Default, Clone, Copy)]
pub struct BnCompileStats {
    pub list_count: u32,
    pub approx_network_rules: u32,
    pub approx_cosmetic_rules: u32,
    pub resource_count: u32,
}

#[repr(C)]
pub struct BnNetworkResult {
    /// `1` if request matched a blocking filter (and was not excepted), `0` otherwise.
    pub matched: u8,
    /// `1` if an exception rule (`@@...`) matched, `0` otherwise.
    pub has_exception: u8,
    /// `1` if an `$important` blocking rule matched, `0` otherwise.
    pub important: u8,
    /// `1` if a local `$redirect` replacement resource is returned in `redirect_mime` + `redirect_body`.
    pub has_redirect: u8,
    /// Null-terminated UTF-8 MIME type (e.g., `"application/javascript"`, `"image/gif"`), or null.
    pub redirect_mime: *mut c_char,
    /// Decoded raw body bytes for `CreateWebResourceResponse`, or empty/null when `has_redirect == 0`.
    pub redirect_body: BnByteBuffer,
    /// Null-terminated UTF-8 URL with tracking parameters stripped by `$removeparam`, or null.
    pub rewritten_url: *mut c_char,
}

impl Default for BnNetworkResult {
    fn default() -> Self {
        Self {
            matched: 0,
            has_exception: 0,
            important: 0,
            has_redirect: 0,
            redirect_mime: ptr::null_mut(),
            redirect_body: BnByteBuffer::default(),
            rewritten_url: ptr::null_mut(),
        }
    }
}

#[repr(C)]
pub struct BnCosmeticResult {
    /// Ready-to-inject CSS stylesheet combining `hide_selectors` and CSS-lowerable `#?#` rules.
    pub element_hide_css: *mut c_char,
    /// Compiled JavaScript bundle for `##+js(...)` scriptlets matching the target URL.
    pub injected_script: *mut c_char,
    /// JSON array of procedural `#?#` action filters requiring in-page DOM evaluation.
    pub procedural_actions_json: *mut c_char,
    /// JSON array of `#@#` exception selectors for dynamic class/id queries.
    pub exceptions_json: *mut c_char,
    /// Total count of CSS hide selectors matched for this URL.
    pub hide_selector_count: u32,
    /// `1` if `$generichide` matched on this URL, `0` otherwise.
    pub generic_hide: u8,
}

impl Default for BnCosmeticResult {
    fn default() -> Self {
        Self {
            element_hide_css: ptr::null_mut(),
            injected_script: ptr::null_mut(),
            procedural_actions_json: ptr::null_mut(),
            exceptions_json: ptr::null_mut(),
            hide_selector_count: 0,
            generic_hide: 0,
        }
    }
}

// ════════════════════════ INTERNAL HELPERS & BUILT-IN UBO RESOURCES ════════════════════════

fn vec_into_byte_buffer(mut v: Vec<u8>) -> BnByteBuffer {
    if v.is_empty() {
        return BnByteBuffer::default();
    }
    v.shrink_to_fit();
    let ptr = v.as_mut_ptr();
    let len = v.len();
    let cap = v.capacity();
    std::mem::forget(v);
    BnByteBuffer { ptr, len, cap }
}

fn string_into_c_char(s: String) -> *mut c_char {
    if s.is_empty() {
        return ptr::null_mut();
    }
    // Replace interior NULs defensively so CString conversion never fails.
    let safe = if s.as_bytes().contains(&0) {
        s.replace('\0', "")
    } else {
        s
    };
    match CString::new(safe) {
        Ok(cs) => cs.into_raw(),
        Err(_) => ptr::null_mut(),
    }
}

unsafe fn c_str_to_str<'a>(ptr: *const c_char) -> Option<&'a str> {
    if ptr.is_null() {
        return None;
    }
    unsafe { CStr::from_ptr(ptr) }.to_str().ok()
}

unsafe fn raw_utf8_to_str<'a>(ptr: *const u8, len: usize) -> Option<&'a str> {
    if ptr.is_null() || len == 0 {
        return Some("");
    }
    let bytes = unsafe { slice::from_raw_parts(ptr, len) };
    std::str::from_utf8(bytes).ok()
}

fn make_resource(
    name: &str,
    aliases: &[&str],
    kind: ResourceType,
    raw_bytes: &[u8],
    permission_bits: u8,
) -> Resource {
    Resource {
        name: name.to_string(),
        aliases: aliases.iter().map(|s| (*s).to_string()).collect(),
        kind,
        content: BASE64_STANDARD.encode(raw_bytes),
        dependencies: Vec::new(),
        permission: PermissionMask::from_bits(permission_bits),
    }
}

/// Built-in core uBlock Origin / Brave compatible redirect resources and scriptlets so `$redirect=`
/// and `##+js(...)` rules work immediately even before external uBO asset bundles are added.
fn builtin_ubo_resources() -> Vec<Resource> {
    const GIF_1X1: &[u8] = &[
        0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00,
        0x00, 0xFF, 0xFF, 0xFF, 0x21, 0xF9, 0x04, 0x01, 0x00, 0x00, 0x00, 0x00, 0x2C, 0x00, 0x00,
        0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x02, 0x01, 0x44, 0x00, 0x3B,
    ];
    const PNG_1X1: &[u8] = &[
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44,
        0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F,
        0x15, 0xC4, 0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0x00,
        0x01, 0x00, 0x00, 0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00, 0x00, 0x00, 0x00, 0x49,
        0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
    ];

    vec![
        // ── Redirect replacements ($redirect=...) ──
        make_resource(
            "noop.js",
            &["noopjs", "blank-js"],
            ResourceType::Mime(MimeType::ApplicationJavascript),
            b"(function() {})();",
            0,
        ),
        make_resource(
            "noop.txt",
            &["nooptext", "empty", "blank-text"],
            ResourceType::Mime(MimeType::TextPlain),
            b"",
            0,
        ),
        make_resource(
            "noop.css",
            &["noopcss", "blank-css"],
            ResourceType::Mime(MimeType::TextCss),
            b"",
            0,
        ),
        make_resource(
            "noop.json",
            &["noopjson"],
            ResourceType::Mime(MimeType::ApplicationJson),
            b"{}",
            0,
        ),
        make_resource(
            "noop.html",
            &["noopframe", "blank-html"],
            ResourceType::Mime(MimeType::TextHtml),
            b"<!DOCTYPE html><html><head><title></title></head><body></body></html>",
            0,
        ),
        make_resource(
            "noop-vast2.xml",
            &["noopvast-2.0", "empty-vast"],
            ResourceType::Mime(MimeType::TextXml),
            b"<VAST version=\"2.0\"></VAST>",
            0,
        ),
        make_resource(
            "noop-vast3.xml",
            &["noopvast-3.0"],
            ResourceType::Mime(MimeType::TextXml),
            b"<VAST version=\"3.0\"></VAST>",
            0,
        ),
        make_resource(
            "1x1.gif",
            &["1x1-transparent.gif"],
            ResourceType::Mime(MimeType::ImageGif),
            GIF_1X1,
            0,
        ),
        make_resource(
            "2x2.png",
            &["2x2-transparent.png", "3x2.png", "3x2-transparent.png", "32x32.png"],
            ResourceType::Mime(MimeType::ImagePng),
            PNG_1X1,
            0,
        ),
        make_resource(
            "googlesyndication_adsbygoogle.js",
            &["googlesyndication.com/adsbygoogle.js", "adsbygoogle.js"],
            ResourceType::Mime(MimeType::ApplicationJavascript),
            b"window.adsbygoogle = window.adsbygoogle || { loaded: true, push: function() {} };",
            0,
        ),
        make_resource(
            "googletagservices_gpt.js",
            &["googletagservices.com/gpt.js", "gpt.js"],
            ResourceType::Mime(MimeType::ApplicationJavascript),
            b"window.googletag = window.googletag || { apiReady: true, cmd: { push: function(fn) { if (typeof fn === 'function') { try { fn(); } catch (_) {} } } }, defineSlot: function() { return this; }, addService: function() { return this; }, enableServices: function() {}, display: function() {}, pubads: function() { return { enableSingleRequest: function() {}, collapseEmptyDivs: function() {}, setTargeting: function() { return this; }, addEventListener: function() { return this; }, refresh: function() {} }; } };",
            0,
        ),
        make_resource(
            "google-analytics_analytics.js",
            &["google-analytics.com/analytics.js", "gtag.js", "googletagmanager_gtm.js"],
            ResourceType::Mime(MimeType::ApplicationJavascript),
            b"(function() { var noop = function() {}; window.ga = window.ga || noop; window.gtag = window.gtag || noop; window.dataLayer = window.dataLayer || []; })();",
            0,
        ),
        make_resource(
            "nobab.js",
            &["bab-defuser.js", "prevent-bab.js"],
            ResourceType::Mime(MimeType::ApplicationJavascript),
            b"(function() { window.BlockAdBlock = window.blockAdBlock = { on: function() { return this; }, onDetected: function() { return this; }, onNotDetected: function(fn) { if (typeof fn === 'function') fn(); return this; }, check: function() { return false; } }; })();",
            0,
        ),
        make_resource(
            "nofab.js",
            &["fuckadblock.js-3.2.0"],
            ResourceType::Mime(MimeType::ApplicationJavascript),
            b"(function() { var Fab = function() {}; Fab.prototype = { check: function() { return false; }, on: function(detected, fn) { if (!detected && typeof fn === 'function') fn(); return this; }, onDetected: function() { return this; }, onNotDetected: function(fn) { if (typeof fn === 'function') fn(); return this; } }; window.FuckAdBlock = Fab; window.fuckAdBlock = new Fab(); })();",
            0,
        ),

        // ── Scriptlets (##+js(...)) ──
        make_resource(
            "set-constant.js",
            &["set", "set.js"],
            ResourceType::Template,
            br#"(function() {
                const chain = "{{1}}";
                let cValue = "{{2}}";
                if (!chain) return;
                if (cValue === "false") cValue = false;
                else if (cValue === "true") cValue = true;
                else if (cValue === "null") cValue = null;
                else if (cValue === "undefined" || cValue === "") cValue = undefined;
                else if (cValue === "noopFunc") cValue = function() {};
                else if (cValue === "trueFunc") cValue = function() { return true; };
                else if (cValue === "falseFunc") cValue = function() { return false; };
                else if (cValue === "emptyArr") cValue = [];
                else if (cValue === "emptyObj") cValue = {};
                else if (cValue === "emptyStr") cValue = "";
                else if (/^-?\d+$/.test(cValue)) cValue = parseInt(cValue, 10);
                const parts = chain.split(".");
                let owner = window;
                for (let i = 0; i < parts.length - 1; i++) {
                    const p = parts[i];
                    if (!(p in owner) || owner[p] == null) owner[p] = {};
                    owner = owner[p];
                }
                const prop = parts[parts.length - 1];
                try {
                    Object.defineProperty(owner, prop, {
                        configurable: false,
                        enumerable: true,
                        get() { return cValue; },
                        set() {}
                    });
                } catch (_) {}
            })();"#,
            0,
        ),
        make_resource(
            "abort-on-property-read.js",
            &["aopr", "aopr.js"],
            ResourceType::Template,
            br#"(function() {
                const chain = "{{1}}";
                if (!chain) return;
                const magic = "bn_aborted_" + Math.random().toString(36).slice(2);
                const parts = chain.split(".");
                let owner = window;
                for (let i = 0; i < parts.length - 1; i++) {
                    const p = parts[i];
                    if (owner[p] == null) owner[p] = {};
                    owner = owner[p];
                }
                const prop = parts[parts.length - 1];
                try {
                    Object.defineProperty(owner, prop, {
                        configurable: true,
                        get() { throw new ReferenceError(magic); },
                        set() { throw new ReferenceError(magic); }
                    });
                    window.addEventListener("error", (ev) => {
                        if (ev && typeof ev.message === "string" && ev.message.includes(magic)) {
                            ev.preventDefault();
                            ev.stopPropagation();
                        }
                    }, true);
                } catch (_) {}
            })();"#,
            0,
        ),
        make_resource(
            "abort-on-property-write.js",
            &["aopw", "aopw.js"],
            ResourceType::Template,
            br#"(function() {
                const prop = "{{1}}";
                if (!prop) return;
                const magic = "bn_aopw_" + Math.random().toString(36).slice(2);
                let val = window[prop];
                try {
                    Object.defineProperty(window, prop, {
                        configurable: true,
                        get() { return val; },
                        set() { throw new ReferenceError(magic); }
                    });
                    window.addEventListener("error", (ev) => {
                        if (ev && typeof ev.message === "string" && ev.message.includes(magic)) {
                            ev.preventDefault();
                            ev.stopPropagation();
                        }
                    }, true);
                } catch (_) {}
            })();"#,
            0,
        ),
        make_resource(
            "window.open-defuser.js",
            &["nowoif", "nowoif.js", "no-window-open-if.js"],
            ResourceType::Template,
            br#"(function() {
                const pattern = "{{1}}";
                const origOpen = window.open;
                const re = pattern ? new RegExp(pattern, "i") : null;
                window.open = function(url) {
                    const s = String(url ?? "");
                    if (!re || re.test(s)) return null;
                    return origOpen.apply(window, arguments);
                };
            })();"#,
            0,
        ),
        make_resource(
            "addEventListener-defuser.js",
            &["aeld", "aeld.js", "prevent-addEventListener.js"],
            ResourceType::Template,
            br#"(function() {
                const typeNeed = "{{1}}";
                const fnNeed = "{{2}}";
                const orig = EventTarget.prototype.addEventListener;
                const typeRe = typeNeed ? new RegExp(typeNeed) : null;
                const fnRe = fnNeed ? new RegExp(fnNeed) : null;
                EventTarget.prototype.addEventListener = function(type, fn) {
                    try {
                        const tStr = String(type ?? "");
                        const fStr = typeof fn === "function" ? Function.prototype.toString.call(fn) : String(fn ?? "");
                        if ((!typeRe || typeRe.test(tStr)) && (!fnRe || fnRe.test(fStr))) return;
                    } catch (_) {}
                    return orig.apply(this, arguments);
                };
            })();"#,
            0,
        ),
        make_resource(
            "no-setTimeout-if.js",
            &["nostif", "nostif.js", "prevent-setTimeout.js"],
            ResourceType::Template,
            br#"(function() {
                const needle = "{{1}}";
                if (!needle) return;
                const re = new RegExp(needle);
                const orig = window.setTimeout;
                window.setTimeout = function(fn, delay) {
                    try {
                        const s = typeof fn === "function" ? Function.prototype.toString.call(fn) : String(fn ?? "");
                        if (re.test(s)) return 0;
                    } catch (_) {}
                    return orig.apply(this, arguments);
                };
            })();"#,
            0,
        ),
        make_resource(
            "no-setInterval-if.js",
            &["nosiif", "nosiif.js", "prevent-setInterval.js"],
            ResourceType::Template,
            br#"(function() {
                const needle = "{{1}}";
                if (!needle) return;
                const re = new RegExp(needle);
                const orig = window.setInterval;
                window.setInterval = function(fn, delay) {
                    try {
                        const s = typeof fn === "function" ? Function.prototype.toString.call(fn) : String(fn ?? "");
                        if (re.test(s)) return 0;
                    } catch (_) {}
                    return orig.apply(this, arguments);
                };
            })();"#,
            0,
        ),
        make_resource(
            "remove-attr.js",
            &["ra", "ra.js"],
            ResourceType::Template,
            br#"(function() {
                const attrs = "{{1}}".split(/\s*\|\s*/).filter(Boolean);
                const sel = "{{2}}" || attrs.map(a => "[" + a + "]").join(",");
                if (!attrs.length || !sel) return;
                const sweep = () => {
                    try {
                        for (const el of document.querySelectorAll(sel)) {
                            for (const a of attrs) el.removeAttribute(a);
                        }
                    } catch (_) {}
                };
                sweep();
                addEventListener("DOMContentLoaded", sweep, { once: true });
            })();"#,
            0,
        ),
        make_resource(
            "remove-class.js",
            &["rc", "rc.js"],
            ResourceType::Template,
            br#"(function() {
                const classes = "{{1}}".split(/\s*\|\s*/).filter(Boolean);
                const sel = "{{2}}" || classes.map(c => "." + CSS.escape(c)).join(",");
                if (!classes.length || !sel) return;
                const sweep = () => {
                    try {
                        for (const el of document.querySelectorAll(sel)) {
                            el.classList.remove(...classes);
                        }
                    } catch (_) {}
                };
                sweep();
                addEventListener("DOMContentLoaded", sweep, { once: true });
            })();"#,
            0,
        ),
    ]
}

fn merge_resources(extra_json: &str) -> Vec<Resource> {
    let mut all = Vec::<Resource>::new();
    let mut seen_names = HashSet::<String>::new();

    if !extra_json.trim().is_empty()
        && let Ok(parsed) = serde_json::from_str::<Vec<Resource>>(extra_json)
    {
        for mut res in parsed {
            if seen_names.contains(&res.name) {
                continue;
            }
            seen_names.insert(res.name.clone());
            res.aliases.retain(|a| seen_names.insert(a.clone()));
            all.push(res);
        }
    }

    for mut builtin in builtin_ubo_resources() {
        if seen_names.contains(&builtin.name) {
            continue;
        }
        seen_names.insert(builtin.name.clone());
        builtin.aliases.retain(|a| seen_names.insert(a.clone()));
        all.push(builtin);
    }

    all
}

fn decode_data_uri(data_uri: &str) -> Option<(String, Vec<u8>)> {
    let rest = data_uri.strip_prefix("data:")?;
    let (meta, payload) = rest.split_once(',')?;
    if let Some(mime) = meta.strip_suffix(";base64") {
        let bytes = BASE64_STANDARD.decode(payload.trim()).ok()?;
        let final_mime = if mime.is_empty() {
            "application/octet-stream"
        } else {
            mime
        };
        Some((final_mime.to_string(), bytes))
    } else {
        let final_mime = meta.split(';').next().unwrap_or("text/plain");
        Some((final_mime.to_string(), payload.as_bytes().to_vec()))
    }
}

fn pack_bnab_blob(
    dat_bytes: &[u8],
    resources_json: &[u8],
    approx_network_rules: u32,
    approx_cosmetic_rules: u32,
) -> Vec<u8> {
    let total = BLOB_HEADER_LEN + dat_bytes.len() + resources_json.len();
    let mut out = Vec::with_capacity(total);
    out.extend_from_slice(&BLOB_MAGIC);
    out.extend_from_slice(&(dat_bytes.len() as u64).to_le_bytes());
    out.extend_from_slice(&(resources_json.len() as u64).to_le_bytes());
    out.extend_from_slice(&approx_network_rules.to_le_bytes());
    out.extend_from_slice(&approx_cosmetic_rules.to_le_bytes());
    debug_assert_eq!(out.len(), BLOB_HEADER_LEN);
    out.extend_from_slice(dat_bytes);
    out.extend_from_slice(resources_json);
    out
}

fn unpack_bnab_blob(blob: &[u8]) -> Result<(&[u8], Option<&str>, u32, u32), ()> {
    if blob.len() >= BLOB_HEADER_LEN && blob[..8] == BLOB_MAGIC {
        let dat_len = u64::from_le_bytes(blob[8..16].try_into().map_err(|_| ())?) as usize;
        let res_len = u64::from_le_bytes(blob[16..24].try_into().map_err(|_| ())?) as usize;
        let net_rules = u32::from_le_bytes(blob[24..28].try_into().map_err(|_| ())?);
        let cos_rules = u32::from_le_bytes(blob[28..32].try_into().map_err(|_| ())?);

        let dat_end = BLOB_HEADER_LEN.checked_add(dat_len).ok_or(())?;
        let total_end = dat_end.checked_add(res_len).ok_or(())?;
        if total_end > blob.len() || dat_len == 0 {
            return Err(());
        }

        let dat_slice = &blob[BLOB_HEADER_LEN..dat_end];
        let res_str = if res_len > 0 {
            Some(std::str::from_utf8(&blob[dat_end..total_end]).map_err(|_| ())?)
        } else {
            None
        };
        Ok((dat_slice, res_str, net_rules, cos_rules))
    } else if !blob.is_empty() {
        // Fallback: raw `Engine::serialize()` `.dat` payload without `BNAB` envelope
        Ok((blob, None, 0, 0))
    } else {
        Err(())
    }
}

fn count_rules_quick(text: &str, is_hosts: bool) -> (u32, u32) {
    let mut net = 0u32;
    let mut cos = 0u32;
    for raw in text.lines() {
        let l = raw.trim();
        if l.is_empty() || l.starts_with('!') || l.starts_with("[Adblock") {
            continue;
        }
        if is_hosts {
            if !l.starts_with('#') {
                net = net.saturating_add(1);
            }
            continue;
        }
        if l.starts_with('#') && !l.starts_with("##") && !l.starts_with("#@#") && !l.starts_with("#?#") && !l.starts_with("#$#") {
            continue;
        }
        if l.contains("##") || l.contains("#@#") || l.contains("#?#") || l.contains("#$#") {
            cos = cos.saturating_add(1);
        } else {
            net = net.saturating_add(1);
        }
    }
    (net, cos)
}

fn configure_engine_memory_policy(engine: &Engine) {
    // Discard rarely-used compiled regexes after 3 minutes, scanning every 60 seconds, to keep RAM tight.
    engine.set_regex_discard_policy(RegexDiscardPolicy {
        cleanup_interval: Duration::from_secs(60),
        discard_unused_time: Duration::from_secs(180),
    });
}

// ════════════════════════ EXPORTED C-ABI FUNCTIONS ════════════════════════

#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_abi_version() -> u32 {
    BN_ADBLOCK_ABI_VERSION
}

/// Assembles uBlock Origin `web_accessible_resources` + `redirect-resources.js` directory into JSON
/// via `adblock::resources::resource_assembler`.
#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_assemble_ubo_resources(
    web_accessible_dir: *const c_char,
    redirect_map_js_path: *const c_char,
    out_json: *mut BnByteBuffer,
) -> i32 {
    if out_json.is_null() {
        return -1;
    }
    unsafe { *out_json = BnByteBuffer::default() };

    let res = catch_unwind(AssertUnwindSafe(|| {
        let dir_str = unsafe { c_str_to_str(web_accessible_dir) }.ok_or(-2)?;
        let map_str = unsafe { c_str_to_str(redirect_map_js_path) }.ok_or(-3)?;
        let dir_path = Path::new(dir_str);
        let map_path = Path::new(map_str);
        if !dir_path.is_dir() || !map_path.is_file() {
            return Err(-4);
        }
        let resources = assemble_web_accessible_resources(dir_path, map_path);
        let json_bytes = serde_json::to_vec(&resources).map_err(|_| -5)?;
        unsafe { *out_json = vec_into_byte_buffer(json_bytes) };
        Ok(0)
    }));

    match res {
        Ok(Ok(code)) => code,
        Ok(Err(err_code)) => err_code,
        Err(_) => -99,
    }
}

/// Compiles multiple filter lists (`Standard` and `Hosts`) + uBO resources into a self-contained
/// FlatBuffers binary blob (`BNAB` v1).
#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_compile_to_blob(
    lists_ptr: *const BnFilterListInput,
    lists_len: usize,
    extra_resources_json_ptr: *const u8,
    extra_resources_json_len: usize,
    out_blob: *mut BnByteBuffer,
    out_stats: *mut BnCompileStats,
) -> i32 {
    if out_blob.is_null() {
        return -1;
    }
    unsafe { *out_blob = BnByteBuffer::default() };
    if !out_stats.is_null() {
        unsafe { *out_stats = BnCompileStats::default() };
    }

    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let mut filter_set = FilterSet::new(false);
        let mut approx_net = 0u32;
        let mut approx_cos = 0u32;
        let mut added_lists = 0u32;

        if !lists_ptr.is_null() && lists_len > 0 {
            let inputs = unsafe { slice::from_raw_parts(lists_ptr, lists_len) };
            for item in inputs {
                let Some(text) = (unsafe { raw_utf8_to_str(item.text_ptr, item.text_len) }) else {
                    continue;
                };
                if text.trim().is_empty() {
                    continue;
                }
                let is_hosts = item.format == 1;
                let (n, c) = count_rules_quick(text, is_hosts);
                approx_net = approx_net.saturating_add(n);
                approx_cos = approx_cos.saturating_add(c);

                let opts = ParseOptions {
                    format: if is_hosts {
                        FilterFormat::Hosts
                    } else {
                        FilterFormat::Standard
                    },
                    rule_types: RuleTypes::All,
                    permissions: PermissionMask::from_bits(item.permissions),
                };
                filter_set.add_filter_list(text.to_owned(), opts);
                added_lists = added_lists.saturating_add(1);
            }
        }

        let extra_res_str =
            unsafe { raw_utf8_to_str(extra_resources_json_ptr, extra_resources_json_len) }
                .unwrap_or("");
        let merged_resources = merge_resources(extra_res_str);
        let res_count = merged_resources.len() as u32;
        let res_json_bytes = serde_json::to_vec(&merged_resources).map_err(|_| -2)?;

        let engine = Engine::new_with_filter_set(filter_set);
        let dat_bytes = engine.serialize();
        let packed = pack_bnab_blob(&dat_bytes, &res_json_bytes, approx_net, approx_cos);

        unsafe {
            *out_blob = vec_into_byte_buffer(packed);
            if !out_stats.is_null() {
                *out_stats = BnCompileStats {
                    list_count: added_lists,
                    approx_network_rules: approx_net,
                    approx_cosmetic_rules: approx_cos,
                    resource_count: res_count,
                };
            }
        }
        Ok(0)
    }));

    match outcome {
        Ok(Ok(code)) => code,
        Ok(Err(code)) => code,
        Err(_) => -99,
    }
}

/// Loads an `Engine` directly from a `BNAB` v1 (or raw `adblock` `.dat`) binary blob without
/// re-parsing plain text filter lists.
#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_engine_from_blob(
    blob_ptr: *const u8,
    blob_len: usize,
    extra_resources_json_ptr: *const u8,
    extra_resources_json_len: usize,
) -> *mut BnEngineHandle {
    if blob_ptr.is_null() || blob_len == 0 {
        return ptr::null_mut();
    }

    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let raw_blob = unsafe { slice::from_raw_parts(blob_ptr, blob_len) };
        let (dat_slice, embedded_res_json, approx_net, approx_cos) =
            unpack_bnab_blob(raw_blob).ok()?;

        let owned_dat = dat_slice.to_vec();
        let mut engine = Engine::default();
        // Zero-copy in-place FlatBuffer loading from owned bytes (`Engine::deserialize_from_owner`)
        unsafe { engine.deserialize_from_owner(owned_dat).ok()? };

        let caller_extra =
            unsafe { raw_utf8_to_str(extra_resources_json_ptr, extra_resources_json_len) }
                .unwrap_or("");
        let resources = if !caller_extra.trim().is_empty() {
            merge_resources(caller_extra)
        } else if let Some(embedded) = embedded_res_json {
            serde_json::from_str::<Vec<Resource>>(embedded)
                .unwrap_or_else(|_| builtin_ubo_resources())
        } else {
            builtin_ubo_resources()
        };

        engine.use_resources(resources);
        configure_engine_memory_policy(&engine);

        let handle = Box::new(BnEngineHandle {
            engine,
            approx_network_rules: approx_net,
            approx_cosmetic_rules: approx_cos,
        });
        Some(Box::into_raw(handle))
    }));

    match outcome {
        Ok(Some(ptr)) => ptr,
        _ => ptr::null_mut(),
    }
}

/// Queries rule count metadata embedded in a loaded `BnEngineHandle`.
#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_engine_get_counts(
    handle: *const BnEngineHandle,
    out_network_rules: *mut u32,
    out_cosmetic_rules: *mut u32,
) {
    if handle.is_null() {
        return;
    }
    unsafe {
        let h = &*handle;
        if !out_network_rules.is_null() {
            *out_network_rules = h.approx_network_rules;
        }
        if !out_cosmetic_rules.is_null() {
            *out_cosmetic_rules = h.approx_cosmetic_rules;
        }
    }
}

/// Destroys a `BnEngineHandle` previously created by `bn_adblock_engine_from_blob`.
#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_engine_destroy(handle: *mut BnEngineHandle) {
    if handle.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
        drop(Box::from_raw(handle));
    }));
}

/// Checks a network request `(url, source_url, request_type)` against the loaded `adblock-rust`
/// engine. Allocates 0 output buffers when the request is allowed without `$redirect` or `$removeparam`.
#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_check_network(
    handle: *const BnEngineHandle,
    url: *const c_char,
    source_url: *const c_char,
    request_type: *const c_char,
    out_result: *mut BnNetworkResult,
) -> i32 {
    if out_result.is_null() {
        return -1;
    }
    unsafe { *out_result = BnNetworkResult::default() };

    if handle.is_null() || url.is_null() {
        return -2;
    }

    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let engine = unsafe { &(*handle).engine };
        let Some(url_str) = (unsafe { c_str_to_str(url) }) else {
            return -3;
        };
        if url_str.is_empty() {
            return 0;
        }

        let source_str = unsafe { c_str_to_str(source_url) }.unwrap_or("");
        let req_type_str = unsafe { c_str_to_str(request_type) }.unwrap_or("other");

        let request = match Request::new(url_str, source_str, req_type_str, "get") {
            Ok(req) => req,
            Err(_) => match Request::new(url_str, "", req_type_str, "get") {
                Ok(fallback_req) => fallback_req,
                Err(_) => return 0,
            },
        };

        let res = engine.check_network_request(&request);
        let should_block = res.should_block();

        let mut ffi_res = BnNetworkResult {
            matched: u8::from(should_block),
            has_exception: u8::from(res.exception.is_some()),
            important: u8::from(res.important),
            has_redirect: 0,
            redirect_mime: ptr::null_mut(),
            redirect_body: BnByteBuffer::default(),
            rewritten_url: ptr::null_mut(),
        };

        // Populate local replacement payload when a `$redirect` / `$redirect-rule` matched on a blocked request
        if should_block
            && let Some(data_uri) = res.redirect.as_deref()
            && let Some((mime, decoded_bytes)) = decode_data_uri(data_uri)
        {
            ffi_res.has_redirect = 1;
            ffi_res.redirect_mime = string_into_c_char(mime);
            ffi_res.redirect_body = vec_into_byte_buffer(decoded_bytes);
        }

        // Populate `$removeparam` stripped URL when the request itself is allowed
        if !should_block
            && let Some(clean_url) = res.rewritten_url
            && !clean_url.is_empty()
            && clean_url != url_str
        {
            ffi_res.rewritten_url = string_into_c_char(clean_url);
        }

        unsafe { *out_result = ffi_res };
        0
    }));

    outcome.unwrap_or(-99)
}

/// Retrieves cosmetic resources for `url`:
/// - `element_hide_css`: batched CSS rules (`display: none !important;` + CSS-lowerable `#?#` style rules)
/// - `injected_script`: compiled `##+js(...)` scriptlet bundle
/// - `procedural_actions_json`: remaining DOM procedural `#?#` rules
/// - `exceptions_json`: `#@#` unhide exceptions
#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_url_cosmetic_resources(
    handle: *const BnEngineHandle,
    url: *const c_char,
    out_result: *mut BnCosmeticResult,
) -> i32 {
    if out_result.is_null() {
        return -1;
    }
    unsafe { *out_result = BnCosmeticResult::default() };

    if handle.is_null() || url.is_null() {
        return -2;
    }

    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let engine = unsafe { &(*handle).engine };
        let Some(url_str) = (unsafe { c_str_to_str(url) }) else {
            return -3;
        };
        if url_str.is_empty() {
            return 0;
        }

        let cos = engine.url_cosmetic_resources(url_str);
        let hide_count = cos.hide_selectors.len() as u32;

        // Build compact batched CSS stylesheet (chunked 128 selectors per rule for fast Chromium parsing)
        let mut css_out = String::with_capacity(cos.hide_selectors.len().saturating_mul(28));
        if !cos.hide_selectors.is_empty() {
            let mut sorted_sels: Vec<&str> = cos.hide_selectors.iter().map(String::as_str).collect();
            sorted_sels.sort_unstable();
            for chunk in sorted_sels.chunks(128) {
                for (i, sel) in chunk.iter().enumerate() {
                    if i > 0 {
                        css_out.push_str(",\n");
                    }
                    css_out.push_str(sel);
                }
                css_out.push_str(" { display: none !important; }\n");
            }
        }

        // Partition `#?#` procedural filters: lower pure-CSS style rules directly into `css_out` via `as_css()`,
        // and keep genuine DOM procedural operators in `remaining_procedural`.
        let mut remaining_procedural = Vec::<String>::new();
        let mut custom_styles_by_decl = HashMap::<String, Vec<String>>::new();
        for action_json in cos.procedural_actions {
            if let Ok(parsed_proc) = serde_json::from_str::<ProceduralOrActionFilter>(&action_json)
                && let Some((sel, style_decl)) = parsed_proc.as_css()
            {
                custom_styles_by_decl
                    .entry(style_decl)
                    .or_default()
                    .push(sel);
            } else {
                remaining_procedural.push(action_json);
            }
        }

        for (style_decl, sels) in custom_styles_by_decl {
            if sels.is_empty() {
                continue;
            }
            css_out.push_str(&sels.join(",\n"));
            css_out.push_str(" { ");
            css_out.push_str(&style_decl);
            if !style_decl.trim_end().ends_with(';') {
                css_out.push(';');
            }
            css_out.push_str(" }\n");
        }

        let proc_json = if remaining_procedural.is_empty() {
            String::new()
        } else {
            serde_json::to_string(&remaining_procedural).unwrap_or_default()
        };

        let exc_json = if cos.exceptions.is_empty() {
            String::new()
        } else {
            serde_json::to_string(&cos.exceptions).unwrap_or_default()
        };

        unsafe {
            *out_result = BnCosmeticResult {
                element_hide_css: string_into_c_char(css_out),
                injected_script: string_into_c_char(cos.injected_script),
                procedural_actions_json: string_into_c_char(proc_json),
                exceptions_json: string_into_c_char(exc_json),
                hide_selector_count: hide_count,
                generic_hide: u8::from(cos.generichide),
            };
        }
        0
    }));

    outcome.unwrap_or(-99)
}

/// Evaluates generic class/id cosmetic selectors dynamically for classes and IDs observed in the DOM.
#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_hidden_class_id_selectors(
    handle: *const BnEngineHandle,
    classes_json: *const c_char,
    ids_json: *const c_char,
    exceptions_json: *const c_char,
    out_css: *mut *mut c_char,
) -> i32 {
    if out_css.is_null() {
        return -1;
    }
    unsafe { *out_css = ptr::null_mut() };

    if handle.is_null() {
        return -2;
    }

    let outcome = catch_unwind(AssertUnwindSafe(|| {
        let engine = unsafe { &(*handle).engine };
        let classes_str = unsafe { c_str_to_str(classes_json) }.unwrap_or("[]");
        let ids_str = unsafe { c_str_to_str(ids_json) }.unwrap_or("[]");
        let exc_str = unsafe { c_str_to_str(exceptions_json) }.unwrap_or("[]");

        let classes: Vec<String> = serde_json::from_str(classes_str).unwrap_or_default();
        let ids: Vec<String> = serde_json::from_str(ids_str).unwrap_or_default();
        let exceptions: HashSet<String> = serde_json::from_str(exc_str).unwrap_or_default();

        let selectors = engine.hidden_class_id_selectors(&classes, &ids, &exceptions);
        if selectors.is_empty() {
            return 0;
        }

        let mut css = String::with_capacity(selectors.len() * 24);
        for chunk in selectors.chunks(128) {
            css.push_str(&chunk.join(",\n"));
            css.push_str(" { display: none !important; }\n");
        }
        unsafe { *out_css = string_into_c_char(css) };
        0
    }));

    outcome.unwrap_or(-99)
}

// ════════════════════════ DEDICATED RUST-SIDE FREE FUNCTIONS ════════════════════════

#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_free_buffer(buf: BnByteBuffer) {
    if buf.ptr.is_null() || buf.cap == 0 {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
        drop(Vec::from_raw_parts(buf.ptr, buf.len, buf.cap));
    }));
}

#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_free_string(ptr: *mut c_char) {
    if ptr.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
        drop(CString::from_raw(ptr));
    }));
}

#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_free_network_result(res: *mut BnNetworkResult) {
    if res.is_null() {
        return;
    }
    unsafe {
        let r = &mut *res;
        if !r.redirect_mime.is_null() {
            bn_adblock_free_string(r.redirect_mime);
            r.redirect_mime = ptr::null_mut();
        }
        if !r.redirect_body.ptr.is_null() {
            let buf = std::mem::take(&mut r.redirect_body);
            bn_adblock_free_buffer(buf);
        }
        if !r.rewritten_url.is_null() {
            bn_adblock_free_string(r.rewritten_url);
            r.rewritten_url = ptr::null_mut();
        }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn bn_adblock_free_cosmetic_result(res: *mut BnCosmeticResult) {
    if res.is_null() {
        return;
    }
    unsafe {
        let r = &mut *res;
        if !r.element_hide_css.is_null() {
            bn_adblock_free_string(r.element_hide_css);
            r.element_hide_css = ptr::null_mut();
        }
        if !r.injected_script.is_null() {
            bn_adblock_free_string(r.injected_script);
            r.injected_script = ptr::null_mut();
        }
        if !r.procedural_actions_json.is_null() {
            bn_adblock_free_string(r.procedural_actions_json);
            r.procedural_actions_json = ptr::null_mut();
        }
        if !r.exceptions_json.is_null() {
            bn_adblock_free_string(r.exceptions_json);
            r.exceptions_json = ptr::null_mut();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn roundtrip_blob_network_redirect_removeparam_and_cosmetics() {
        let standard_rules = "\
||ads.example.com^\n\
@@||ads.example.com/allow.js$script\n\
||googlesyndication.com/pagead/js/adsbygoogle.js$script,redirect=googlesyndication_adsbygoogle.js\n\
*$removeparam=utm_source\n\
*$removeparam=fbclid\n\
vnnews.example##.catfish-bet-banner\n\
vnnews.example##+js(set, hasAdblock, false)\n";
        let hosts_rules = "0.0.0.0 8xbet999.xyz\n127.0.0.1 kubet88.top\n";

        let inputs = [
            BnFilterListInput {
                text_ptr: standard_rules.as_ptr(),
                text_len: standard_rules.len(),
                format: 0,
                permissions: 0xFF,
            },
            BnFilterListInput {
                text_ptr: hosts_rules.as_ptr(),
                text_len: hosts_rules.len(),
                format: 1,
                permissions: 0,
            },
        ];

        let mut blob = BnByteBuffer::default();
        let mut stats = BnCompileStats::default();
        let rc = bn_adblock_compile_to_blob(
            inputs.as_ptr(),
            inputs.len(),
            ptr::null(),
            0,
            &mut blob,
            &mut stats,
        );
        assert_eq!(rc, 0);
        assert!(blob.len > BLOB_HEADER_LEN);
        assert_eq!(stats.list_count, 2);

        let handle = bn_adblock_engine_from_blob(blob.ptr, blob.len, ptr::null(), 0);
        assert!(!handle.is_null());
        bn_adblock_free_buffer(blob);

        // 1. Blocked network request
        let url_block = CString::new("https://ads.example.com/banner.js").unwrap();
        let src_page = CString::new("https://vnnews.example/article").unwrap();
        let t_script = CString::new("script").unwrap();
        let mut net_res = BnNetworkResult::default();
        assert_eq!(
            bn_adblock_check_network(
                handle,
                url_block.as_ptr(),
                src_page.as_ptr(),
                t_script.as_ptr(),
                &mut net_res
            ),
            0
        );
        assert_eq!(net_res.matched, 1);
        bn_adblock_free_network_result(&mut net_res);

        // 2. Exception rule
        let url_allow = CString::new("https://ads.example.com/allow.js").unwrap();
        assert_eq!(
            bn_adblock_check_network(
                handle,
                url_allow.as_ptr(),
                src_page.as_ptr(),
                t_script.as_ptr(),
                &mut net_res
            ),
            0
        );
        assert_eq!(net_res.matched, 0);
        assert_eq!(net_res.has_exception, 1);
        bn_adblock_free_network_result(&mut net_res);

        // 3. $redirect surrogate script
        let url_redir =
            CString::new("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js").unwrap();
        assert_eq!(
            bn_adblock_check_network(
                handle,
                url_redir.as_ptr(),
                src_page.as_ptr(),
                t_script.as_ptr(),
                &mut net_res
            ),
            0
        );
        assert_eq!(net_res.matched, 1);
        assert_eq!(net_res.has_redirect, 1);
        let mime = unsafe { CStr::from_ptr(net_res.redirect_mime) }.to_str().unwrap();
        assert_eq!(mime, "application/javascript");
        assert!(net_res.redirect_body.len > 10);
        bn_adblock_free_network_result(&mut net_res);

        // 4. $removeparam URL stripping
        let url_track =
            CString::new("https://vnnews.example/post?id=42&utm_source=fb&fbclid=abc123").unwrap();
        let t_doc = CString::new("document").unwrap();
        assert_eq!(
            bn_adblock_check_network(
                handle,
                url_track.as_ptr(),
                src_page.as_ptr(),
                t_doc.as_ptr(),
                &mut net_res
            ),
            0
        );
        assert_eq!(net_res.matched, 0);
        assert!(!net_res.rewritten_url.is_null());
        let cleaned = unsafe { CStr::from_ptr(net_res.rewritten_url) }.to_str().unwrap();
        assert_eq!(cleaned, "https://vnnews.example/post?id=42");
        bn_adblock_free_network_result(&mut net_res);

        // 5. Hosts format gambling domain
        let url_bet = CString::new("https://8xbet999.xyz/promo").unwrap();
        assert_eq!(
            bn_adblock_check_network(
                handle,
                url_bet.as_ptr(),
                src_page.as_ptr(),
                t_doc.as_ptr(),
                &mut net_res
            ),
            0
        );
        assert_eq!(net_res.matched, 1);
        bn_adblock_free_network_result(&mut net_res);

        // 6. Cosmetic CSS + ##+js(...) scriptlet
        let mut cos_res = BnCosmeticResult::default();
        assert_eq!(
            bn_adblock_url_cosmetic_resources(handle, src_page.as_ptr(), &mut cos_res),
            0
        );
        let css = unsafe { CStr::from_ptr(cos_res.element_hide_css) }.to_str().unwrap();
        let js = unsafe { CStr::from_ptr(cos_res.injected_script) }.to_str().unwrap();
        assert!(css.contains(".catfish-bet-banner"));
        assert!(js.contains("hasAdblock"));
        bn_adblock_free_cosmetic_result(&mut cos_res);

        bn_adblock_engine_destroy(handle);
    }
}
