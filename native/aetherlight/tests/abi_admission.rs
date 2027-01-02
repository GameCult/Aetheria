use aetherlight::{
    AlBuffer, AlStatus, AlWorld, al_abi_version, al_create, al_export, al_free_buffer,
    al_free_world, al_open, al_query, al_submit,
};
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::ptr::{null, null_mut};
use uuid::Uuid;

// ============================================================================
// Self-contained canonical MessagePack value codec (preserves Bin & key order)
// ============================================================================

#[derive(Clone, Debug, PartialEq)]
enum Msg {
    Nil,
    Bool(bool),
    Uint(u64),
    Int(i64),
    F32(f32),
    F64(f64),
    Str(String),
    Bin(Vec<u8>),
    Array(Vec<Msg>),
    Map(Vec<(Msg, Msg)>),
}

impl Msg {
    fn map(entries: Vec<(&str, Msg)>) -> Self {
        Self::Map(
            entries
                .into_iter()
                .map(|(k, v)| (Msg::Str(k.to_owned()), v))
                .collect(),
        )
    }

    fn tagged(ty: &str, data: Msg) -> Self {
        Self::map(vec![("type", Msg::Str(ty.to_owned())), ("data", data)])
    }

    fn unit_tag(ty: &str) -> Self {
        Self::map(vec![("type", Msg::Str(ty.to_owned()))])
    }

    fn s(v: &str) -> Self {
        Self::Str(v.to_owned())
    }

    fn get(&self, key: &str) -> Option<&Msg> {
        let Msg::Map(entries) = self else {
            return None;
        };
        entries.iter().find_map(|(k, v)| match k {
            Msg::Str(s) if s == key => Some(v),
            _ => None,
        })
    }

    fn get_mut(&mut self, key: &str) -> Option<&mut Msg> {
        let Msg::Map(entries) = self else {
            return None;
        };
        entries.iter_mut().find_map(|(k, v)| match k {
            Msg::Str(s) if s == key => Some(v),
            _ => None,
        })
    }

    fn as_str(&self) -> Option<&str> {
        match self {
            Msg::Str(s) => Some(s),
            _ => None,
        }
    }

    fn as_uuid(&self) -> Option<Uuid> {
        match self {
            Msg::Bin(b) if b.len() == 16 => Uuid::from_slice(b).ok(),
            Msg::Str(s) => Uuid::parse_str(s).ok(),
            _ => None,
        }
    }

    fn as_uuid_str(&self) -> Option<String> {
        self.as_uuid().map(|u| u.to_string())
    }

    fn as_u64(&self) -> Option<u64> {
        match self {
            Msg::Uint(u) => Some(*u),
            Msg::Int(i) if *i >= 0 => Some(*i as u64),
            _ => None,
        }
    }

    fn as_bool(&self) -> Option<bool> {
        match self {
            Msg::Bool(b) => Some(*b),
            _ => None,
        }
    }

    fn as_array(&self) -> Option<&[Msg]> {
        match self {
            Msg::Array(a) => Some(a),
            _ => None,
        }
    }

    fn as_array_mut(&mut self) -> Option<&mut Vec<Msg>> {
        match self {
            Msg::Array(a) => Some(a),
            _ => None,
        }
    }

    fn encode(&self) -> Vec<u8> {
        let mut out = Vec::new();
        self.encode_into(&mut out);
        out
    }

    fn encode_into(&self, out: &mut Vec<u8>) {
        match self {
            Msg::Nil => out.push(0xc0),
            Msg::Bool(false) => out.push(0xc2),
            Msg::Bool(true) => out.push(0xc3),
            Msg::Uint(v) => {
                if *v <= 0x7f {
                    out.push(*v as u8);
                } else if *v <= u8::MAX as u64 {
                    out.push(0xcc);
                    out.push(*v as u8);
                } else if *v <= u16::MAX as u64 {
                    out.push(0xcd);
                    out.extend_from_slice(&(*v as u16).to_be_bytes());
                } else if *v <= u32::MAX as u64 {
                    out.push(0xce);
                    out.extend_from_slice(&(*v as u32).to_be_bytes());
                } else {
                    out.push(0xcf);
                    out.extend_from_slice(&v.to_be_bytes());
                }
            }
            Msg::Int(v) => {
                if *v >= 0 {
                    Msg::Uint(*v as u64).encode_into(out);
                } else if *v >= -32 {
                    out.push((*v as i8) as u8);
                } else if *v >= i8::MIN as i64 {
                    out.push(0xd0);
                    out.push((*v as i8) as u8);
                } else if *v >= i16::MIN as i64 {
                    out.push(0xd1);
                    out.extend_from_slice(&(*v as i16).to_be_bytes());
                } else if *v >= i32::MIN as i64 {
                    out.push(0xd2);
                    out.extend_from_slice(&(*v as i32).to_be_bytes());
                } else {
                    out.push(0xd3);
                    out.extend_from_slice(&v.to_be_bytes());
                }
            }
            Msg::F32(v) => {
                out.push(0xca);
                out.extend_from_slice(&v.to_be_bytes());
            }
            Msg::F64(v) => {
                out.push(0xcb);
                out.extend_from_slice(&v.to_be_bytes());
            }
            Msg::Str(s) => {
                let b = s.as_bytes();
                if b.len() <= 31 {
                    out.push(0xa0 | (b.len() as u8));
                } else if b.len() <= u8::MAX as usize {
                    out.push(0xd9);
                    out.push(b.len() as u8);
                } else if b.len() <= u16::MAX as usize {
                    out.push(0xda);
                    out.extend_from_slice(&(b.len() as u16).to_be_bytes());
                } else {
                    out.push(0xdb);
                    out.extend_from_slice(&(b.len() as u32).to_be_bytes());
                }
                out.extend_from_slice(b);
            }
            Msg::Bin(b) => {
                if b.len() <= u8::MAX as usize {
                    out.push(0xc4);
                    out.push(b.len() as u8);
                } else if b.len() <= u16::MAX as usize {
                    out.push(0xc5);
                    out.extend_from_slice(&(b.len() as u16).to_be_bytes());
                } else {
                    out.push(0xc6);
                    out.extend_from_slice(&(b.len() as u32).to_be_bytes());
                }
                out.extend_from_slice(b);
            }
            Msg::Array(items) => {
                if items.len() <= 15 {
                    out.push(0x90 | (items.len() as u8));
                } else if items.len() <= u16::MAX as usize {
                    out.push(0xdc);
                    out.extend_from_slice(&(items.len() as u16).to_be_bytes());
                } else {
                    out.push(0xdd);
                    out.extend_from_slice(&(items.len() as u32).to_be_bytes());
                }
                for item in items {
                    item.encode_into(out);
                }
            }
            Msg::Map(entries) => {
                if entries.len() <= 15 {
                    out.push(0x80 | (entries.len() as u8));
                } else if entries.len() <= u16::MAX as usize {
                    out.push(0xde);
                    out.extend_from_slice(&(entries.len() as u16).to_be_bytes());
                } else {
                    out.push(0xdf);
                    out.extend_from_slice(&(entries.len() as u32).to_be_bytes());
                }
                for (k, v) in entries {
                    k.encode_into(out);
                    v.encode_into(out);
                }
            }
        }
    }

    fn decode(bytes: &[u8]) -> Self {
        let mut pos = 0;
        let val = Self::decode_at(bytes, &mut pos);
        assert_eq!(pos, bytes.len(), "trailing bytes in MsgPack decode");
        val
    }

    fn decode_at(bytes: &[u8], pos: &mut usize) -> Self {
        let m = bytes[*pos];
        *pos += 1;
        let read_exact = |p: &mut usize, n: usize| -> &[u8] {
            let s = &bytes[*p..*p + n];
            *p += n;
            s
        };
        match m {
            0x00..=0x7f => Msg::Uint(u64::from(m)),
            0xe0..=0xff => Msg::Int(i64::from(m as i8)),
            0xc0 => Msg::Nil,
            0xc2 => Msg::Bool(false),
            0xc3 => Msg::Bool(true),
            0xcc => Msg::Uint(u64::from(read_exact(pos, 1)[0])),
            0xcd => {
                let s = read_exact(pos, 2);
                Msg::Uint(u64::from(u16::from_be_bytes([s[0], s[1]])))
            }
            0xce => {
                let s = read_exact(pos, 4);
                Msg::Uint(u64::from(u32::from_be_bytes([s[0], s[1], s[2], s[3]])))
            }
            0xcf => {
                let s = read_exact(pos, 8);
                Msg::Uint(u64::from_be_bytes(s.try_into().unwrap()))
            }
            0xd0 => Msg::Int(i64::from(read_exact(pos, 1)[0] as i8)),
            0xd1 => {
                let s = read_exact(pos, 2);
                Msg::Int(i64::from(i16::from_be_bytes([s[0], s[1]])))
            }
            0xd2 => {
                let s = read_exact(pos, 4);
                Msg::Int(i64::from(i32::from_be_bytes([s[0], s[1], s[2], s[3]])))
            }
            0xd3 => {
                let s = read_exact(pos, 8);
                Msg::Int(i64::from_be_bytes(s.try_into().unwrap()))
            }
            0xca => {
                let s = read_exact(pos, 4);
                Msg::F32(f32::from_be_bytes(s.try_into().unwrap()))
            }
            0xcb => {
                let s = read_exact(pos, 8);
                Msg::F64(f64::from_be_bytes(s.try_into().unwrap()))
            }
            0xa0..=0xbf => {
                let len = usize::from(m & 0x1f);
                Msg::Str(std::str::from_utf8(read_exact(pos, len)).unwrap().to_owned())
            }
            0xd9 => {
                let len = usize::from(read_exact(pos, 1)[0]);
                Msg::Str(std::str::from_utf8(read_exact(pos, len)).unwrap().to_owned())
            }
            0xda => {
                let s = read_exact(pos, 2);
                let len = usize::from(u16::from_be_bytes([s[0], s[1]]));
                Msg::Str(std::str::from_utf8(read_exact(pos, len)).unwrap().to_owned())
            }
            0xdb => {
                let s = read_exact(pos, 4);
                let len = u32::from_be_bytes([s[0], s[1], s[2], s[3]]) as usize;
                Msg::Str(std::str::from_utf8(read_exact(pos, len)).unwrap().to_owned())
            }
            0xc4 => {
                let len = usize::from(read_exact(pos, 1)[0]);
                Msg::Bin(read_exact(pos, len).to_vec())
            }
            0xc5 => {
                let s = read_exact(pos, 2);
                let len = usize::from(u16::from_be_bytes([s[0], s[1]]));
                Msg::Bin(read_exact(pos, len).to_vec())
            }
            0xc6 => {
                let s = read_exact(pos, 4);
                let len = u32::from_be_bytes([s[0], s[1], s[2], s[3]]) as usize;
                Msg::Bin(read_exact(pos, len).to_vec())
            }
            0x90..=0x9f => {
                let len = usize::from(m & 0x0f);
                Msg::Array((0..len).map(|_| Self::decode_at(bytes, pos)).collect())
            }
            0xdc => {
                let s = read_exact(pos, 2);
                let len = usize::from(u16::from_be_bytes([s[0], s[1]]));
                Msg::Array((0..len).map(|_| Self::decode_at(bytes, pos)).collect())
            }
            0xdd => {
                let s = read_exact(pos, 4);
                let len = u32::from_be_bytes([s[0], s[1], s[2], s[3]]) as usize;
                Msg::Array((0..len).map(|_| Self::decode_at(bytes, pos)).collect())
            }
            0x80..=0x8f => {
                let len = usize::from(m & 0x0f);
                Msg::Map(
                    (0..len)
                        .map(|_| {
                            let k = Self::decode_at(bytes, pos);
                            let v = Self::decode_at(bytes, pos);
                            (k, v)
                        })
                        .collect(),
                )
            }
            0xde => {
                let s = read_exact(pos, 2);
                let len = usize::from(u16::from_be_bytes([s[0], s[1]]));
                Msg::Map(
                    (0..len)
                        .map(|_| {
                            let k = Self::decode_at(bytes, pos);
                            let v = Self::decode_at(bytes, pos);
                            (k, v)
                        })
                        .collect(),
                )
            }
            0xdf => {
                let s = read_exact(pos, 4);
                let len = u32::from_be_bytes([s[0], s[1], s[2], s[3]]) as usize;
                Msg::Map(
                    (0..len)
                        .map(|_| {
                            let k = Self::decode_at(bytes, pos);
                            let v = Self::decode_at(bytes, pos);
                            (k, v)
                        })
                        .collect(),
                )
            }
            other => panic!("unexpected marker 0x{other:02x}"),
        }
    }
}

// ============================================================================
// Safe FFI Wrapper Helpers
// ============================================================================

#[derive(Debug)]
struct WorldHandle(*mut AlWorld);

impl Drop for WorldHandle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { al_free_world(self.0) };
        }
    }
}

fn take_buf(buf: AlBuffer) -> Vec<u8> {
    if buf.ptr.is_null() || buf.len == 0 {
        unsafe { al_free_buffer(buf) };
        return Vec::new();
    }
    let slice = unsafe { std::slice::from_raw_parts(buf.ptr, buf.len) };
    let out = slice.to_vec();
    unsafe { al_free_buffer(buf) };
    out
}

fn take_slot(slot: &mut AlBuffer) -> Vec<u8> {
    let buf = std::mem::replace(
        slot,
        AlBuffer {
            ptr: null_mut(),
            len: 0,
        },
    );
    take_buf(buf)
}

fn ffi_create(req: &Msg) -> Result<(WorldHandle, Msg), (i32, Msg)> {
    let bytes = req.encode();
    let mut world = null_mut();
    let mut out_buf = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let mut out_err = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let status = unsafe {
        al_create(
            bytes.as_ptr(),
            bytes.len(),
            &mut world,
            &mut out_buf,
            &mut out_err,
        )
    };
    let ok_bytes = take_buf(out_buf);
    let err_bytes = take_buf(out_err);
    if status == AlStatus::Ok as i32 {
        assert!(!world.is_null());
        assert!(err_bytes.is_empty());
        Ok((WorldHandle(world), Msg::decode(&ok_bytes)))
    } else {
        assert!(world.is_null());
        assert!(ok_bytes.is_empty());
        Err((status, Msg::decode(&err_bytes)))
    }
}

fn ffi_open(journal: &[u8], meta: &Msg) -> Result<(WorldHandle, Msg), (i32, Msg)> {
    let meta_bytes = meta.encode();
    let mut world = null_mut();
    let mut out_buf = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let mut out_err = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let status = unsafe {
        al_open(
            journal.as_ptr(),
            journal.len(),
            meta_bytes.as_ptr(),
            meta_bytes.len(),
            &mut world,
            &mut out_buf,
            &mut out_err,
        )
    };
    let ok_bytes = take_buf(out_buf);
    let err_bytes = take_buf(out_err);
    if status == AlStatus::Ok as i32 {
        assert!(!world.is_null());
        assert!(err_bytes.is_empty());
        Ok((WorldHandle(world), Msg::decode(&ok_bytes)))
    } else {
        assert!(world.is_null());
        assert!(ok_bytes.is_empty());
        Err((status, Msg::decode(&err_bytes)))
    }
}

fn ffi_submit_raw(world: &WorldHandle, req_bytes: &[u8]) -> Result<Msg, (i32, Msg)> {
    let mut out_buf = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let mut out_err = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let status = unsafe {
        al_submit(
            world.0,
            req_bytes.as_ptr(),
            req_bytes.len(),
            &mut out_buf,
            &mut out_err,
        )
    };
    let ok_bytes = take_buf(out_buf);
    let err_bytes = take_buf(out_err);
    if status == AlStatus::Ok as i32 {
        assert!(err_bytes.is_empty());
        Ok(Msg::decode(&ok_bytes))
    } else {
        assert!(ok_bytes.is_empty());
        Err((status, Msg::decode(&err_bytes)))
    }
}

fn ffi_submit(world: &WorldHandle, rev: u64, command: Msg) -> Result<Msg, (i32, Msg)> {
    let req = Msg::map(vec![
        ("expected_revision", Msg::Uint(rev)),
        ("command", command),
    ]);
    ffi_submit_raw(world, &req.encode())
}

fn ffi_export(world: &WorldHandle) -> Result<Vec<u8>, (i32, Msg)> {
    let mut out_buf = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let mut out_err = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let status = unsafe { al_export(world.0, &mut out_buf, &mut out_err) };
    let ok_bytes = take_buf(out_buf);
    let err_bytes = take_buf(out_err);
    if status == AlStatus::Ok as i32 {
        assert!(err_bytes.is_empty());
        Ok(ok_bytes)
    } else {
        assert!(ok_bytes.is_empty());
        Err((status, Msg::decode(&err_bytes)))
    }
}

fn ffi_query_raw(world: &WorldHandle, req_bytes: &[u8]) -> Result<Msg, (i32, Msg)> {
    let mut out_buf = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let mut out_err = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let status = unsafe {
        al_query(
            world.0,
            req_bytes.as_ptr(),
            req_bytes.len(),
            &mut out_buf,
            &mut out_err,
        )
    };
    let ok_bytes = take_buf(out_buf);
    let err_bytes = take_buf(out_err);
    if status == AlStatus::Ok as i32 {
        assert!(err_bytes.is_empty());
        Ok(Msg::decode(&ok_bytes))
    } else {
        assert!(ok_bytes.is_empty());
        Err((status, Msg::decode(&err_bytes)))
    }
}

fn ffi_query(world: &WorldHandle, query: Msg) -> Result<Msg, (i32, Msg)> {
    ffi_query_raw(world, &query.encode())
}

fn query_head(world: &WorldHandle) -> (u64, String) {
    let head = ffi_query(world, Msg::tagged("observer", Msg::unit_tag("head"))).unwrap();
    (
        head.get("revision").unwrap().as_u64().unwrap(),
        head.get("state_digest").unwrap().as_str().unwrap().to_owned(),
    )
}

fn query_lookup_key(world: &WorldHandle, schema: &str, record: &str) -> Option<(String, String)> {
    let res = ffi_query(
        world,
        Msg::tagged(
            "system",
            Msg::tagged(
                "lookup_import_key",
                Msg::map(vec![(
                    "key",
                    Msg::map(vec![("schema", Msg::s(schema)), ("record", Msg::s(record))]),
                )]),
            ),
        ),
    )
    .unwrap();
    let found = res.get("found").unwrap();
    if matches!(found, Msg::Nil) {
        None
    } else {
        let ty = found.get("type").unwrap().as_str().unwrap().to_owned();
        let id = found
            .get("data")
            .unwrap()
            .get("id")
            .unwrap()
            .as_uuid_str()
            .unwrap();
        Some((ty, id))
    }
}

fn standard_world() -> (WorldHandle, BTreeMap<String, String>) {
    let genesis = Msg::map(vec![
        ("owner", Msg::s("owner@aetheria.test")),
        ("title", Msg::s("ABI Admission World")),
        (
            "declarations",
            Msg::Array(vec![
                Msg::tagged(
                    "place",
                    Msg::map(vec![
                        ("handle", Msg::s("station")),
                        ("label", Msg::s("Station Alpha")),
                        (
                            "key",
                            Msg::tagged(
                                "installation",
                                Msg::map(vec![("installation_id", Msg::s("inst-alpha"))]),
                            ),
                        ),
                    ]),
                ),
                Msg::tagged(
                    "place",
                    Msg::map(vec![
                        ("handle", Msg::s("bay")),
                        ("label", Msg::s("Docking Bay")),
                        (
                            "key",
                            Msg::tagged(
                                "custody",
                                Msg::map(vec![
                                    ("subject_key", Msg::s("pilot-1")),
                                    ("slot", Msg::s("airlock")),
                                ]),
                            ),
                        ),
                    ]),
                ),
                Msg::tagged(
                    "resource",
                    Msg::map(vec![
                        ("handle", Msg::s("fuel")),
                        ("label", Msg::s("Helium-3")),
                    ]),
                ),
                Msg::tagged(
                    "route",
                    Msg::map(vec![
                        ("handle", Msg::s("hatch")),
                        ("label", Msg::s("Airlock Hatch")),
                        ("from", Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("station"))]))),
                        ("to", Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("bay"))]))),
                        ("access", Msg::unit_tag("public")),
                        ("cost", Msg::Uint(1)),
                    ]),
                ),
                Msg::tagged(
                    "affordance",
                    Msg::map(vec![
                        ("handle", Msg::s("order_only")),
                        ("kind", Msg::s("issue_order")),
                        (
                            "outcome_bands",
                            Msg::Array(vec![Msg::map(vec![("weight", Msg::Uint(1))])]),
                        ),
                        ("carries_speech", Msg::Bool(false)),
                        ("carries_order", Msg::Bool(true)),
                    ]),
                ),
                Msg::tagged(
                    "affordance",
                    Msg::map(vec![
                        ("handle", Msg::s("ping")),
                        ("kind", Msg::s("ping_room")),
                        (
                            "preconditions",
                            Msg::Array(vec![Msg::tagged(
                                "can_broadcast",
                                Msg::map(vec![("via", Msg::unit_tag("colocated"))]),
                            )]),
                        ),
                        (
                            "outcome_bands",
                            Msg::Array(vec![Msg::map(vec![("weight", Msg::Uint(1))])]),
                        ),
                        ("carries_speech", Msg::Bool(true)),
                        ("carries_order", Msg::Bool(false)),
                    ]),
                ),
                Msg::tagged(
                    "subject",
                    Msg::map(vec![
                        ("handle", Msg::s("subj_a")),
                        ("label", Msg::s("Subject Alpha")),
                        ("kind", Msg::s("person")),
                        (
                            "affordances",
                            Msg::Array(vec![
                                Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("order_only"))])),
                                Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("ping"))])),
                            ]),
                        ),
                        ("position", Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("station"))]))),
                        (
                            "import_key",
                            Msg::map(vec![
                                ("schema", Msg::s("aetheria.subject")),
                                ("record", Msg::s("subj-alpha")),
                            ]),
                        ),
                    ]),
                ),
                Msg::tagged(
                    "subject",
                    Msg::map(vec![
                        ("handle", Msg::s("subj_b")),
                        ("label", Msg::s("Subject Beta")),
                        ("kind", Msg::s("person")),
                        (
                            "affordances",
                            Msg::Array(vec![
                                Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("order_only"))])),
                                Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("ping"))])),
                            ]),
                        ),
                        ("position", Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("station"))]))),
                        (
                            "import_key",
                            Msg::map(vec![
                                ("schema", Msg::s("aetheria.subject")),
                                ("record", Msg::s("subj-beta")),
                            ]),
                        ),
                    ]),
                ),
                Msg::tagged(
                    "subject",
                    Msg::map(vec![
                        ("handle", Msg::s("guild")),
                        ("label", Msg::s("Harbour Guild")),
                        ("kind", Msg::s("institution")),
                    ]),
                ),
                Msg::tagged(
                    "channel",
                    Msg::map(vec![
                        ("handle", Msg::s("private_wire")),
                        ("label", Msg::s("Private Wire")),
                        (
                            "reach",
                            Msg::tagged(
                                "subjects",
                                Msg::map(vec![(
                                    "members",
                                    Msg::Array(vec![Msg::tagged(
                                        "draft",
                                        Msg::map(vec![("handle", Msg::s("subj_a"))]),
                                    )]),
                                )]),
                            ),
                        ),
                        (
                            "controller",
                            Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("subj_b"))])),
                        ),
                    ]),
                ),
            ]),
        ),
        (
            "operations",
            Msg::Array(vec![
                Msg::tagged(
                    "close_route",
                    Msg::map(vec![(
                        "route",
                        Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("hatch"))])),
                    )]),
                ),
                Msg::tagged(
                    "admit",
                    Msg::map(vec![
                        ("holder", Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("subj_a"))]))),
                        ("resource", Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("fuel"))]))),
                        ("qty", Msg::Uint(10)),
                        ("evidence", Msg::s("genesis:manifest:1")),
                    ]),
                ),
                Msg::tagged(
                    "open_forum",
                    Msg::map(vec![
                        ("grievance", Msg::s("salvage_claim")),
                        ("forum", Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("guild"))]))),
                        (
                            "standing",
                            Msg::tagged(
                                "place_subtree",
                                Msg::map(vec![(
                                    "place",
                                    Msg::tagged("draft", Msg::map(vec![("handle", Msg::s("station"))])),
                                )]),
                            ),
                        ),
                    ]),
                ),
            ]),
        ),
        ("evidence", Msg::Array(vec![Msg::s("genesis:manifest:1")])),
    ]);
    let (world, _) = ffi_create(&genesis).expect("standard world creation succeeds");
    let mut ids = BTreeMap::new();
    ids.insert(
        "station".into(),
        query_lookup_key(&world, "aetheria.installation", "inst-alpha")
            .unwrap()
            .1,
    );
    ids.insert(
        "bay".into(),
        query_lookup_key(&world, "aetheria.custody", "airlock/pilot-1")
            .unwrap()
            .1,
    );
    ids.insert(
        "subj_a".into(),
        query_lookup_key(&world, "aetheria.subject", "subj-alpha")
            .unwrap()
            .1,
    );
    ids.insert(
        "subj_b".into(),
        query_lookup_key(&world, "aetheria.subject", "subj-beta")
            .unwrap()
            .1,
    );
    // Pull genesis delta to grab affordance, resource, route, and channel IDs
    let deltas = ffi_query(
        &world,
        Msg::tagged(
            "system",
            Msg::tagged(
                "pull_deltas",
                Msg::map(vec![
                    ("from_revision", Msg::Uint(0)),
                    ("max_commits", Msg::Uint(10)),
                ]),
            ),
        ),
    )
    .unwrap();
    let resolved = deltas.get("commits").unwrap().as_array().unwrap()[0]
        .get("effect")
        .unwrap()
        .get("data")
        .unwrap()
        .get("resolved")
        .unwrap();
    for aff in resolved.get("affordances").unwrap().as_array().unwrap() {
        let kind = aff.get("kind").unwrap().as_str().unwrap();
        let id = aff.get("affordance_id").unwrap().as_uuid_str().unwrap();
        ids.insert(format!("aff_{kind}"), id);
    }
    for ent in resolved.get("entities").unwrap().as_array().unwrap() {
        if ent.get("kind").unwrap().as_str().unwrap() == "resource" {
            ids.insert(
                "fuel".into(),
                ent.get("entity_id").unwrap().as_uuid_str().unwrap(),
            );
        }
    }
    for r in resolved.get("routes").unwrap().as_array().unwrap() {
        ids.insert(
            "hatch".into(),
            r.get("edge_id").unwrap().as_uuid_str().unwrap(),
        );
    }
    for ch in resolved.get("channels").unwrap().as_array().unwrap() {
        ids.insert(
            "private_wire".into(),
            ch.get("entity_id").unwrap().as_uuid_str().unwrap(),
        );
    }
    (world, ids)
}

fn has_msgpack_bin_marker(bytes: &[u8], payload: &[u8]) -> bool {
    // 0xc4 <len:u8> <payload>
    bytes
        .windows(2 + payload.len())
        .any(|w| w[0] == 0xc4 && w[1] as usize == payload.len() && &w[2..] == payload)
}

// ============================================================================
// 7 Required Integration Tests (strictly via the 8 extern "C" exports)
// ============================================================================

#[test]
fn request_framing_accepts_reordered_maps_rejects_arrays_dupes_trailing() {
    let (world, ids) = standard_world();
    let head0 = query_head(&world);

    // 1. Reordered map keys at top-level, nested command, AND tagged variant fields!
    let reordered_submit = Msg::map(vec![
        (
            "command",
            Msg::map(vec![
                ("data", Msg::map(vec![("minutes", Msg::Uint(5))])),
                ("type", Msg::s("advance_time")),
            ]),
        ),
        ("expected_revision", Msg::Uint(0)),
    ]);
    let receipt = ffi_submit_raw(&world, &reordered_submit.encode())
        .expect("reordered map keys must succeed");
    assert_eq!(receipt.get("resulting_revision").unwrap().as_u64(), Some(1));

    let head1 = query_head(&world);
    assert_eq!(head1.0, 1);
    assert_ne!(head1.1, head0.1);

    // Valid nested data-before-type maps on QueryRequest::System(LookupImportKey) must succeed
    let reordered_query = Msg::map(vec![
        (
            "data",
            Msg::map(vec![
                (
                    "data",
                    Msg::map(vec![(
                        "key",
                        Msg::map(vec![
                            ("record", Msg::s("subj-alpha")),
                            ("schema", Msg::s("aetheria.subject")),
                        ]),
                    )]),
                ),
                ("type", Msg::s("lookup_import_key")),
            ]),
        ),
        ("type", Msg::s("system")),
    ]);
    let found = ffi_query_raw(&world, &reordered_query.encode())
        .expect("valid data-before-type nested maps must succeed");
    assert_eq!(
        found
            .get("found")
            .unwrap()
            .get("data")
            .unwrap()
            .get("id")
            .unwrap()
            .as_uuid_str()
            .as_deref(),
        Some(ids["subj_a"].as_str())
    );

    // 2. Array-encoded top-level SubmitRequest
    let arr_top = Msg::Array(vec![
        Msg::Uint(1),
        Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(5))])),
    ]);
    let (status, _) = ffi_submit_raw(&world, &arr_top.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);
    assert_eq!(query_head(&world), head1);

    // 3. Array-encoded nested enum variant payload (AdvanceTime { minutes })
    let arr_variant = Msg::map(vec![
        ("expected_revision", Msg::Uint(1)),
        (
            "command",
            Msg::tagged("advance_time", Msg::Array(vec![Msg::Uint(5)])),
        ),
    ]);
    let (status, _) = ffi_submit_raw(&world, &arr_variant.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);
    assert_eq!(query_head(&world), head1);

    // 4. Array-encoded nested struct inside query (type-then-data AND data-before-type)
    let arr_nested_struct = Msg::tagged(
        "system",
        Msg::tagged(
            "lookup_import_key",
            Msg::map(vec![(
                "key",
                Msg::Array(vec![Msg::s("aetheria.subject"), Msg::s("subj-alpha")]),
            )]),
        ),
    );
    let (status, _) = ffi_query_raw(&world, &arr_nested_struct.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);

    let data_first_lookup = Msg::map(vec![
        (
            "data",
            Msg::map(vec![
                (
                    "data",
                    Msg::map(vec![(
                        "key",
                        Msg::Array(vec![Msg::s("aetheria.subject"), Msg::s("subj-alpha")]),
                    )]),
                ),
                ("type", Msg::s("lookup_import_key")),
            ]),
        ),
        ("type", Msg::s("system")),
    ]);
    let (status, _) = ffi_query_raw(&world, &data_first_lookup.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);

    // 4b. data-before-type with array-encoded FactBatchItemDto in DeclareFactsBatch
    let data_first_batch = Msg::map(vec![
        ("expected_revision", Msg::Uint(1)),
        (
            "command",
            Msg::map(vec![
                (
                    "data",
                    Msg::map(vec![(
                        "records",
                        Msg::Array(vec![Msg::Array(vec![
                            Msg::Nil,
                            Msg::s("Batch"),
                            Msg::unit_tag("none"),
                            Msg::s("Statement."),
                            Msg::unit_tag("ruled"),
                            Msg::Array(vec![]),
                            Msg::Nil,
                            Msg::Array(vec![]),
                            Msg::s("certain"),
                        ])]),
                    )]),
                ),
                ("type", Msg::s("declare_facts_batch")),
            ]),
        ),
    ]);
    let (status, _) = ffi_submit_raw(&world, &data_first_batch.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);
    assert_eq!(query_head(&world), head1);

    // 4c. data-before-type with array-encoded RoleBindingDto in Act
    let data_first_act = Msg::map(vec![
        ("expected_revision", Msg::Uint(1)),
        (
            "command",
            Msg::map(vec![
                (
                    "data",
                    Msg::map(vec![
                        ("actor", Msg::s(&ids["subj_a"])),
                        ("affordance", Msg::s(&ids["aff_issue_order"])),
                        (
                            "bindings",
                            Msg::Array(vec![Msg::Array(vec![
                                Msg::s("target"),
                                Msg::tagged(
                                    "subject",
                                    Msg::map(vec![("id", Msg::s(&ids["subj_b"]))]),
                                ),
                            ])]),
                        ),
                        ("order_payload", Msg::Bin(vec![1, 2, 3])),
                    ]),
                ),
                ("type", Msg::s("act")),
            ]),
        ),
    ]);
    let (status, _) = ffi_submit_raw(&world, &data_first_act.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);
    assert_eq!(query_head(&world), head1);

    // 4d. Nested tagged enum with data-before-type and array-encoded inner struct (FactKeyDto::Reputation)
    let data_first_nested_enum = Msg::map(vec![
        ("expected_revision", Msg::Uint(1)),
        (
            "command",
            Msg::map(vec![
                (
                    "data",
                    Msg::map(vec![(
                        "records",
                        Msg::Array(vec![Msg::map(vec![
                            ("label", Msg::s("Nested")),
                            (
                                "key",
                                Msg::map(vec![
                                    (
                                        "data",
                                        Msg::Array(vec![
                                            Msg::s(&ids["subj_a"]),
                                            Msg::s("capability"),
                                            Msg::s("ev-1"),
                                        ]),
                                    ),
                                    ("type", Msg::s("reputation")),
                                ]),
                            ),
                            ("statement", Msg::s("Nested enum array test.")),
                            ("standing", Msg::unit_tag("ruled")),
                            ("confidence", Msg::s("certain")),
                        ])]),
                    )]),
                ),
                ("type", Msg::s("declare_facts_batch")),
            ]),
        ),
    ]);
    let (status, _) = ffi_submit_raw(&world, &data_first_nested_enum.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);
    assert_eq!(query_head(&world), head1);

    // 5. Duplicate map keys
    let dup_map = Msg::Map(vec![
        (Msg::s("expected_revision"), Msg::Uint(1)),
        (Msg::s("expected_revision"), Msg::Uint(1)),
        (
            Msg::s("command"),
            Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(5))])),
        ),
    ]);
    let (status, _) = ffi_submit_raw(&world, &dup_map.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);
    assert_eq!(query_head(&world), head1);

    // 6. Non-string map key (integer key 0)
    let int_key_map = Msg::Map(vec![
        (Msg::Uint(0), Msg::Uint(1)),
        (
            Msg::s("command"),
            Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(5))])),
        ),
    ]);
    let (status, _) = ffi_submit_raw(&world, &int_key_map.encode()).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);
    assert_eq!(query_head(&world), head1);

    // 7. Depth > 32
    let mut deep = Msg::Uint(1);
    for _ in 0..34 {
        deep = Msg::map(vec![("k", deep)]);
    }
    let (status, _) = ffi_query_raw(&world, &deep.encode()).unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);

    // 8. Trailing bytes after valid frame
    let mut trailing = Msg::tagged("observer", Msg::unit_tag("head")).encode();
    trailing.push(0x00);
    let (status, _) = ffi_query_raw(&world, &trailing).unwrap_err();
    assert_eq!(status, AlStatus::NotCanonical as i32);
    assert_eq!(query_head(&world), head1);
}

#[test]
fn order_payload_bin_and_carries_order_enforced() {
    let (world, ids) = standard_world();
    let subj_a = &ids["subj_a"];
    let order_aff = &ids["aff_issue_order"];
    let ping_aff = &ids["aff_ping_room"];
    let payload = vec![0xDE, 0xAD, 0xBE, 0xEF, 0x01];

    // 1. Order-only affordance (carries_order=true, effect_slots=[], carries_speech=false) succeeds with Bin
    let act_req = Msg::map(vec![
        ("expected_revision", Msg::Uint(0)),
        (
            "command",
            Msg::tagged(
                "act",
                Msg::map(vec![
                    ("actor", Msg::s(subj_a)),
                    ("affordance", Msg::s(order_aff)),
                    ("order_payload", Msg::Bin(payload.clone())),
                ]),
            ),
        ),
    ]);
    let encoded_req = act_req.encode();
    assert!(has_msgpack_bin_marker(&encoded_req, &payload));
    let receipt = ffi_submit_raw(&world, &encoded_req).expect("order-only act succeeds");
    assert_eq!(receipt.get("resulting_revision").unwrap().as_u64(), Some(1));
    assert!(receipt.get("event_id").is_some());
    let expected_digest = format!("sha256:{:x}", Sha256::digest(&payload));
    assert_eq!(
        receipt.get("order_payload_digest").unwrap().as_str(),
        Some(expected_digest.as_str())
    );

    // Check PullDeltas encodes invocation.order_payload as MsgPack bin
    let delta_req = Msg::tagged(
        "system",
        Msg::tagged(
            "pull_deltas",
            Msg::map(vec![
                ("from_revision", Msg::Uint(1)),
                ("max_commits", Msg::Uint(1)),
            ]),
        ),
    );
    let mut out_buf = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let mut out_err = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let qbytes = delta_req.encode();
    let status = unsafe { al_query(world.0, qbytes.as_ptr(), qbytes.len(), &mut out_buf, &mut out_err) };
    assert_eq!(status, 0);
    let raw_delta_bytes = take_buf(out_buf);
    take_buf(out_err);
    assert!(
        has_msgpack_bin_marker(&raw_delta_bytes, &payload),
        "PullDeltas must encode order_payload as MsgPack bin"
    );
    let head1 = query_head(&world);

    // 2. Reject array-encoded order_payload (opt_bin_bytes refuses visit_seq)
    let arr_payload_req = Msg::map(vec![
        ("expected_revision", Msg::Uint(1)),
        (
            "command",
            Msg::tagged(
                "act",
                Msg::map(vec![
                    ("actor", Msg::s(subj_a)),
                    ("affordance", Msg::s(order_aff)),
                    (
                        "order_payload",
                        Msg::Array(payload.iter().map(|b| Msg::Uint(*b as u64)).collect()),
                    ),
                ]),
            ),
        ),
    ]);
    let (status, _) = ffi_submit_raw(&world, &arr_payload_req.encode()).unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);
    assert_eq!(query_head(&world), head1);

    // 3. (None, true) => OrderRequired
    let (status, err) = ffi_submit(
        &world,
        1,
        Msg::tagged(
            "act",
            Msg::map(vec![
                ("actor", Msg::s(subj_a)),
                ("affordance", Msg::s(order_aff)),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::ActionRejected as i32);
    assert_eq!(
        err.get("action_mismatches").unwrap().as_array().unwrap()[0]
            .get("type")
            .unwrap()
            .as_str(),
        Some("order_required")
    );
    assert_eq!(query_head(&world), head1);

    // 4. (Some(_), false) => OrderNotCarried
    let (status, err) = ffi_submit(
        &world,
        1,
        Msg::tagged(
            "act",
            Msg::map(vec![
                ("actor", Msg::s(subj_a)),
                ("affordance", Msg::s(ping_aff)),
                ("speech", Msg::s("ping!")),
                ("order_payload", Msg::Bin(vec![1, 2])),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::ActionRejected as i32);
    assert_eq!(
        err.get("action_mismatches").unwrap().as_array().unwrap()[0]
            .get("type")
            .unwrap()
            .as_str(),
        Some("order_not_carried")
    );

    // 5. Empty order_payload => EmptyOrderPayload
    let (status, err) = ffi_submit(
        &world,
        1,
        Msg::tagged(
            "act",
            Msg::map(vec![
                ("actor", Msg::s(subj_a)),
                ("affordance", Msg::s(order_aff)),
                ("order_payload", Msg::Bin(Vec::new())),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::ActionRejected as i32);
    assert_eq!(
        err.get("action_mismatches").unwrap().as_array().unwrap()[0]
            .get("type")
            .unwrap()
            .as_str(),
        Some("empty_order_payload")
    );

    // 6. >4096B order_payload => ActionRejected with OrderPayloadTooLarge (and OrderNotCarried on non-order affordance)
    let (status, err) = ffi_submit(
        &world,
        1,
        Msg::tagged(
            "act",
            Msg::map(vec![
                ("actor", Msg::s(subj_a)),
                ("affordance", Msg::s(order_aff)),
                ("order_payload", Msg::Bin(vec![0xAA; 4097])),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::ActionRejected as i32);
    assert_eq!(
        err.get("action_mismatches").unwrap().as_array().unwrap()[0]
            .get("type")
            .unwrap()
            .as_str(),
        Some("order_payload_too_large")
    );
    assert_eq!(query_head(&world), head1);

    let (status, err) = ffi_submit(
        &world,
        1,
        Msg::tagged(
            "act",
            Msg::map(vec![
                ("actor", Msg::s(subj_a)),
                ("affordance", Msg::s(ping_aff)),
                ("speech", Msg::s("ping!")),
                ("order_payload", Msg::Bin(vec![0xAA; 4097])),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::ActionRejected as i32);
    assert_eq!(
        err.get("action_mismatches").unwrap().as_array().unwrap()[0]
            .get("type")
            .unwrap()
            .as_str(),
        Some("order_not_carried")
    );
    assert_eq!(query_head(&world), head1);

    // 7. Forged order_payload_digest with recomputed WorldCommit.digest fails al_open with CorruptJournal
    let exported = ffi_export(&world).unwrap();
    let mut journal_msg = Msg::decode(&exported);
    assert_eq!(journal_msg.encode(), exported, "Msg roundtrip must be byte-exact");
    {
        let commits = journal_msg.get_mut("commits").unwrap().as_array_mut().unwrap();
        let acted_commit = &mut commits[1];
        *acted_commit
            .get_mut("effect")
            .unwrap()
            .get_mut("event")
            .unwrap()
            .get_mut("order_payload_digest")
            .unwrap() = Msg::s("sha256:0000000000000000000000000000000000000000000000000000000000000000");
        *acted_commit.get_mut("digest").unwrap() = Msg::s("");
        let recomputed = format!("sha256:{:x}", Sha256::digest(&acted_commit.encode()));
        *acted_commit.get_mut("digest").unwrap() = Msg::Str(recomputed);
    }
    let forged_journal = journal_msg.encode();
    let (status, _) = ffi_open(&forged_journal, &Msg::map(vec![])).unwrap_err();
    assert_eq!(status, AlStatus::CorruptJournal as i32);
}

#[test]
fn forged_ids_principal_and_import_key_collisions_refused_atomically() {
    let (world, ids) = standard_world();
    let head0 = query_head(&world);

    // 1. Forged UUIDs (SubjectId, EntityId, EdgeId, AffordanceId)
    let forged_uuid = Uuid::new_v4().to_string();
    let (status, _) = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "relocate_subject",
            Msg::map(vec![
                ("subject", Msg::s(&forged_uuid)),
                ("route", Msg::s(&ids["hatch"])),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::PatchRejected as i32);
    assert_eq!(query_head(&world), head0);

    let (status, _) = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "act",
            Msg::map(vec![
                ("actor", Msg::s(&ids["subj_a"])),
                ("affordance", Msg::s(&forged_uuid)),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::AffordanceDenied as i32);
    assert_eq!(query_head(&world), head0);

    // 2. Forged Principal caller field / raw WorldPatch / post-genesis DeclareAffordance
    let forged_caller_req = Msg::map(vec![
        ("expected_revision", Msg::Uint(0)),
        ("caller", Msg::s("owner@aetheria.test")),
        (
            "command",
            Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(1))])),
        ),
    ]);
    let (status, _) = ffi_submit_raw(&world, &forged_caller_req.encode()).unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);

    let raw_patch_req = Msg::map(vec![
        ("expected_revision", Msg::Uint(0)),
        ("command", Msg::tagged("admit_patch", Msg::map(vec![]))),
    ]);
    let (status, _) = ffi_submit_raw(&world, &raw_patch_req.encode()).unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);

    let decl_aff_req = Msg::map(vec![
        ("expected_revision", Msg::Uint(0)),
        ("command", Msg::tagged("declare_affordance", Msg::map(vec![]))),
    ]);
    let (status, _) = ffi_submit_raw(&world, &decl_aff_req.encode()).unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);
    assert_eq!(query_head(&world), head0);

    // 3. Cross-partition collision: RegisterPlace trying to reuse subj_a's import key
    let (status, err) = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "register_place",
            Msg::map(vec![
                ("handle", Msg::s("dup_place")),
                ("label", Msg::s("Dup Place")),
                (
                    "key",
                    Msg::tagged(
                        "installation",
                        Msg::map(vec![("installation_id", Msg::s("inst-alpha"))]),
                    ),
                ),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::PatchRejected as i32);
    assert_eq!(
        err.get("patch_mismatches").unwrap().as_array().unwrap()[0]
            .get("mismatch")
            .unwrap()
            .as_str(),
        Some("import_key_held")
    );
    assert_eq!(query_head(&world), head0);

    // 4. Malformed ImportKey (leading space, >192B custody subject_key, >159B reputation event_ref)
    let (status, _) = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "register_place",
            Msg::map(vec![
                ("handle", Msg::s("bad_place")),
                ("label", Msg::s("Bad Place")),
                (
                    "key",
                    Msg::tagged(
                        "installation",
                        Msg::map(vec![("installation_id", Msg::s(" bad"))]),
                    ),
                ),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::PatchRejected as i32);

    let (status, _) = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "register_place",
            Msg::map(vec![
                ("handle", Msg::s("long_custody")),
                ("label", Msg::s("Long Custody")),
                (
                    "key",
                    Msg::tagged(
                        "custody",
                        Msg::map(vec![
                            ("subject_key", Msg::s(&"x".repeat(193))),
                            ("slot", Msg::s("pod")),
                        ]),
                    ),
                ),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);
    assert_eq!(query_head(&world), head0);

    // 5. Intra-patch collision across Place + Subject in genesis (admit_resolved writes zero rows)
    let collision_genesis = Msg::map(vec![
        ("owner", Msg::s("owner@aetheria.test")),
        ("title", Msg::s("Collision Genesis")),
        (
            "declarations",
            Msg::Array(vec![
                Msg::tagged(
                    "place",
                    Msg::map(vec![
                        ("handle", Msg::s("p1")),
                        ("label", Msg::s("Place 1")),
                        (
                            "key",
                            Msg::tagged(
                                "installation",
                                Msg::map(vec![("installation_id", Msg::s("shared-key"))]),
                            ),
                        ),
                    ]),
                ),
                Msg::tagged(
                    "subject",
                    Msg::map(vec![
                        ("handle", Msg::s("s1")),
                        ("label", Msg::s("Subject 1")),
                        ("kind", Msg::s("person")),
                        (
                            "import_key",
                            Msg::map(vec![
                                ("schema", Msg::s("aetheria.installation")),
                                ("record", Msg::s("shared-key")),
                            ]),
                        ),
                    ]),
                ),
            ]),
        ),
    ]);
    let (status, err) = ffi_create(&collision_genesis).unwrap_err();
    assert_eq!(status, AlStatus::PatchRejected as i32);
    assert_eq!(
        err.get("patch_mismatches").unwrap().as_array().unwrap()[0]
            .get("mismatch")
            .unwrap()
            .as_str(),
        Some("duplicate_import_key")
    );

    // 6. Intra-patch collision inside DeclareFactsBatch writes zero rows atomically
    let dup_batch = Msg::tagged(
        "declare_facts_batch",
        Msg::map(vec![(
            "records",
            Msg::Array(vec![
                Msg::map(vec![
                    ("label", Msg::s("Fact One")),
                    (
                        "key",
                        Msg::tagged(
                            "economy_record",
                            Msg::map(vec![("record_id", Msg::s("unique-rec-1"))]),
                        ),
                    ),
                    ("statement", Msg::s("First fact statement.")),
                    ("standing", Msg::unit_tag("ruled")),
                    ("confidence", Msg::s("certain")),
                ]),
                Msg::map(vec![
                    ("label", Msg::s("Fact Two")),
                    (
                        "key",
                        Msg::tagged(
                            "economy_record",
                            Msg::map(vec![("record_id", Msg::s("unique-rec-1"))]),
                        ),
                    ),
                    ("statement", Msg::s("Second fact statement.")),
                    ("standing", Msg::unit_tag("ruled")),
                    ("confidence", Msg::s("certain")),
                ]),
            ]),
        )]),
    );
    let (status, _) = ffi_submit(&world, 0, dup_batch).unwrap_err();
    assert_eq!(status, AlStatus::PatchRejected as i32);
    assert_eq!(query_head(&world), head0);
    assert_eq!(
        query_lookup_key(&world, "aetheria.record", "unique-rec-1"),
        None,
        "failed batch must not write first fact"
    );

    // 7. ImportKey on Resource is refused at genesis (deny_unknown_fields)
    let res_with_key = Msg::map(vec![
        ("owner", Msg::s("owner@aetheria.test")),
        ("title", Msg::s("Res Key")),
        (
            "declarations",
            Msg::Array(vec![Msg::tagged(
                "resource",
                Msg::map(vec![
                    ("handle", Msg::s("r1")),
                    ("label", Msg::s("Fuel")),
                    (
                        "import_key",
                        Msg::map(vec![
                            ("schema", Msg::s("aetheria.res")),
                            ("record", Msg::s("r1")),
                        ]),
                    ),
                ]),
            )]),
        ),
    ]);
    let (status, _) = ffi_create(&res_with_key).unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);

    // 8. Edge target inside CreateCommitment Authorized precondition is rejected with BadInput (no EdgeId->EntityId cast)
    let edge_in_auth = Msg::tagged(
        "create_commitment",
        Msg::map(vec![
            ("subject", Msg::s(&ids["subj_a"])),
            ("kind", Msg::s("routine")),
            ("due", Msg::Uint(10)),
            ("period", Msg::Uint(10)),
            (
                "checks",
                Msg::Array(vec![Msg::tagged(
                    "authorized",
                    Msg::map(vec![
                        (
                            "over",
                            Msg::tagged("edge", Msg::map(vec![("id", Msg::s(&ids["hatch"]))])),
                        ),
                        ("kind", Msg::s("docking")),
                    ]),
                )]),
            ),
            ("statement", Msg::s("Keep watch on hatch.")),
        ]),
    );
    let (status, _) = ffi_submit(&world, 0, edge_in_auth).unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);
    assert_eq!(query_head(&world), head0);
}

#[test]
fn open_handles_large_journal_truncation_stale_and_corrupt() {
    let (world, ids) = standard_world();
    let mut rev = 0u64;

    // Commit a stale export early (rev 1)
    let receipt1 = ffi_submit(
        &world,
        rev,
        Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(1))])),
    )
    .unwrap();
    rev = receipt1.get("resulting_revision").unwrap().as_u64().unwrap();
    let stale_export = ffi_export(&world).unwrap();

    // Grow journal past 1 MiB (MAX_FRAME_BYTES) using order_payloads of 4096 bytes (~280 commits > 1.1 MiB)
    let big_payload = vec![0x42; 4096];
    for _ in 0..280 {
        let r = ffi_submit(
            &world,
            rev,
            Msg::tagged(
                "act",
                Msg::map(vec![
                    ("actor", Msg::s(&ids["subj_a"])),
                    ("affordance", Msg::s(&ids["aff_issue_order"])),
                    ("order_payload", Msg::Bin(big_payload.clone())),
                ]),
            ),
        )
        .unwrap();
        rev = r.get("resulting_revision").unwrap().as_u64().unwrap();
    }
    let large_export = ffi_export(&world).unwrap();
    assert!(
        large_export.len() > 1_048_576,
        "large export must exceed MAX_FRAME_BYTES (got {} bytes)",
        large_export.len()
    );
    let (full_rev, full_digest) = query_head(&world);
    assert_eq!(full_rev, 281);

    // 1. Separate journal (>1 MiB, <=64 MiB) + OpenMeta opens cleanly
    let expected_meta = Msg::map(vec![(
        "expected_head",
        Msg::map(vec![
            ("revision", Msg::Uint(full_rev)),
            ("state_digest", Msg::s(&full_digest)),
        ]),
    )]);
    let (reopened, head) = ffi_open(&large_export, &expected_meta).expect("large journal opens");
    assert_eq!(head.get("revision").unwrap().as_u64(), Some(full_rev));
    assert_eq!(
        head.get("state_digest").unwrap().as_str(),
        Some(full_digest.as_str())
    );
    drop(reopened);

    // 2. Stale export with newer expected_head => HeadMismatch (10)
    let (status, _) = ffi_open(&stale_export, &expected_meta).unwrap_err();
    assert_eq!(status, AlStatus::HeadMismatch as i32);

    // 3. Tail-dropped export with full expected_head => HeadMismatch (10)
    let mut truncated_msg = Msg::decode(&large_export);
    truncated_msg
        .get_mut("commits")
        .unwrap()
        .as_array_mut()
        .unwrap()
        .pop();
    let (status, _) = ffi_open(&truncated_msg.encode(), &expected_meta).unwrap_err();
    assert_eq!(status, AlStatus::HeadMismatch as i32);

    // 4. Tampered commit => CorruptJournal (8)
    let mut tampered = Msg::decode(&stale_export);
    *tampered.get_mut("commits").unwrap().as_array_mut().unwrap()[1]
        .get_mut("digest")
        .unwrap() = Msg::s("sha256:bad");
    let (status, _) = ffi_open(&tampered.encode(), &Msg::map(vec![])).unwrap_err();
    assert_eq!(status, AlStatus::CorruptJournal as i32);

    // 5. v1 commit schema => UnsupportedSchema (9)
    let mut v1_msg = Msg::decode(&stale_export);
    *v1_msg.get_mut("commits").unwrap().as_array_mut().unwrap()[0]
        .get_mut("schema")
        .unwrap() = Msg::s("aetherlight.world_commit.v1");
    let (status, _) = ffi_open(&v1_msg.encode(), &Msg::map(vec![])).unwrap_err();
    assert_eq!(status, AlStatus::UnsupportedSchema as i32);

    // 6. Non-canonical journal (reordered map keys in export) => CorruptJournal (8)
    let mut non_canon = Msg::decode(&stale_export);
    if let Msg::Map(entries) = &mut non_canon {
        entries.reverse();
    }
    let (status, _) = ffi_open(&non_canon.encode(), &Msg::map(vec![])).unwrap_err();
    assert_eq!(status, AlStatus::CorruptJournal as i32);
}

#[test]
fn observer_vs_system_query_and_pull_deltas_contract() {
    let (world, ids) = standard_world();
    let subj_a = &ids["subj_a"];
    let subj_b = &ids["subj_b"];
    let station = &ids["station"];
    let mut rev = 0u64;

    // 1. Declare a batch with: one Canonical keyed fact (witnessed at station) and one Ruled fact (delivered ONLY to subj_b)
    let r = ffi_submit(
        &world,
        rev,
        Msg::tagged(
            "declare_facts_batch",
            Msg::map(vec![(
                "records",
                Msg::Array(vec![
                    Msg::map(vec![
                        ("label", Msg::s("Tariff")),
                        (
                            "key",
                            Msg::tagged(
                                "economy_record",
                                Msg::map(vec![("record_id", Msg::s("tariff-42"))]),
                            ),
                        ),
                        ("statement", Msg::s("Harbour tariff doubled.")),
                        (
                            "standing",
                            Msg::tagged(
                                "canonical",
                                Msg::map(vec![("evidence", Msg::s("njordr:rec:42"))]),
                            ),
                        ),
                        ("evidence", Msg::Array(vec![Msg::s("njordr:rec:42")])),
                        ("witness_at", Msg::s(station)),
                        ("confidence", Msg::s("certain")),
                    ]),
                    Msg::map(vec![
                        ("label", Msg::s("Secret Ruling")),
                        (
                            "key",
                            Msg::tagged(
                                "trigger",
                                Msg::map(vec![("definition_id", Msg::s("trig-secret"))]),
                            ),
                        ),
                        ("statement", Msg::s("Only Beta knows this ruling.")),
                        ("standing", Msg::unit_tag("ruled")),
                        ("deliver_to", Msg::Array(vec![Msg::s(subj_b)])),
                        ("confidence", Msg::s("certain")),
                    ]),
                ]),
            )]),
        ),
    )
    .unwrap();
    rev = r.get("resulting_revision").unwrap().as_u64().unwrap();

    // 2. Obligation owed by subj_a to subj_b, due at 5; advance clock to 10 so pressure hits subj_a ONLY
    let r = ffi_submit(
        &world,
        rev,
        Msg::tagged(
            "create_commitment",
            Msg::map(vec![
                ("subject", Msg::s(subj_a)),
                ("counterparty", Msg::s(subj_b)),
                ("kind", Msg::s("obligation")),
                ("due", Msg::Uint(5)),
                ("statement", Msg::s("Owe 50 credits to Beta.")),
            ]),
        ),
    )
    .unwrap();
    rev = r.get("resulting_revision").unwrap().as_u64().unwrap();

    let r = ffi_submit(
        &world,
        rev,
        Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(10))])),
    )
    .unwrap();
    rev = r.get("resulting_revision").unwrap().as_u64().unwrap();

    // 3. Query ObserverKnowledge for subj_a and subj_b symmetrically
    let view_a = ffi_query(
        &world,
        Msg::tagged(
            "observer",
            Msg::tagged("knowledge", Msg::map(vec![("actor", Msg::s(subj_a))])),
        ),
    )
    .unwrap();
    let view_b = ffi_query(
        &world,
        Msg::tagged(
            "observer",
            Msg::tagged("knowledge", Msg::map(vec![("actor", Msg::s(subj_b))])),
        ),
    )
    .unwrap();

    // Check every ObserverSnapshotDto field is present
    for field in [
        "world_id",
        "revision",
        "now",
        "state_digest",
        "subject_id",
        "label",
        "kind",
        "import_key",
        "retired",
        "position",
        "last_acted_at",
        "affordances",
        "routes",
        "controls",
        "holdings",
        "dependencies",
        "authority",
        "offices_held",
        "offices_granted",
        "redress",
        "commitments_owed_by_self",
        "favors_owed_to_self",
        "pressures",
        "knowledge",
    ] {
        assert!(view_a.get(field).is_some(), "missing field {field} on view_a");
        assert!(view_b.get(field).is_some(), "missing field {field} on view_b");
    }

    // Passive channel member subj_a does NOT see private_wire in controls; controller subj_b DOES!
    assert!(view_a.get("controls").unwrap().as_array().unwrap().is_empty());
    assert_eq!(view_b.get("controls").unwrap().as_array().unwrap().len(), 1);

    // Redress omits standing
    let redress_a = view_a.get("redress").unwrap().as_array().unwrap();
    assert_eq!(redress_a.len(), 1);
    assert!(redress_a[0].get("standing").is_none());

    // Commitments / Favors owed: subj_a owes 1, subj_b has 1 favor owed (without checks!)
    assert_eq!(
        view_a
            .get("commitments_owed_by_self")
            .unwrap()
            .as_array()
            .unwrap()
            .len(),
        1
    );
    assert!(
        view_a
            .get("favors_owed_to_self")
            .unwrap()
            .as_array()
            .unwrap()
            .is_empty()
    );
    let favors_b = view_b.get("favors_owed_to_self").unwrap().as_array().unwrap();
    assert_eq!(favors_b.len(), 1);
    assert!(favors_b[0].get("checks").is_none());
    assert_eq!(favors_b[0].get("promisor").unwrap().as_uuid_str().as_deref(), Some(subj_a.as_str()));

    // Pressures: on self only (subj_a pressed, subj_b unpressed)
    assert_eq!(view_a.get("pressures").unwrap().as_array().unwrap().len(), 1);
    assert!(view_b.get("pressures").unwrap().as_array().unwrap().is_empty());

    // Knowledge epistemic gate: subj_a knows 1 fact (Tariff), subj_b knows 2 (Tariff + Secret Ruling)
    let know_a = view_a.get("knowledge").unwrap().as_array().unwrap();
    let know_b = view_b.get("knowledge").unwrap().as_array().unwrap();
    assert_eq!(know_a.len(), 1);
    assert_eq!(know_b.len(), 2);
    for row in know_b {
        // EvidenceRef stripped, Ruled collapsed to Canonical!
        assert!(row.get("evidence").is_none());
        let standing = row.get("standing").unwrap();
        assert_eq!(standing.get("type").unwrap().as_str(), Some("canonical"));
        assert!(standing.get("data").is_none());
        assert!(row.get("import_key").is_some());
    }

    // 4. PullDeltas contract: all 4 EvidenceRef sites stripped, Ruled preserved, rev 0 included, bounds enforced
    let batch = ffi_query(
        &world,
        Msg::tagged(
            "system",
            Msg::tagged(
                "pull_deltas",
                Msg::map(vec![
                    ("from_revision", Msg::Uint(0)),
                    ("max_commits", Msg::Uint(512)),
                ]),
            ),
        ),
    )
    .unwrap();
    assert_eq!(batch.get("has_more").unwrap().as_bool(), Some(false));
    assert_eq!(batch.get("next_revision").unwrap().as_u64(), Some(rev + 1));
    let commits = batch.get("commits").unwrap().as_array().unwrap();
    assert_eq!(commits.len(), (rev + 1) as usize);

    // Site 1 & 4: rev 0 WorldCreated (no resolved.evidence, ResolvedOp::Admit has no evidence)
    assert_eq!(commits[0].get("revision").unwrap().as_u64(), Some(0));
    let wc = commits[0].get("effect").unwrap();
    assert_eq!(wc.get("type").unwrap().as_str(), Some("world_created"));
    let wc_res = wc.get("data").unwrap().get("resolved").unwrap();
    assert!(wc_res.get("evidence").is_none());
    let admit_op = wc_res
        .get("operations")
        .unwrap()
        .as_array()
        .unwrap()
        .iter()
        .find(|op| op.get("type").unwrap().as_str() == Some("admit"))
        .expect("genesis has Admit op");
    assert!(admit_op.get("data").unwrap().get("evidence").is_none());

    // Site 2 & 3: rev 1 PatchAdmitted (no resolved.evidence, Canonical fact has no evidence, Ruled fact preserves ruled!)
    let pa = commits[1].get("effect").unwrap();
    assert_eq!(pa.get("type").unwrap().as_str(), Some("patch_admitted"));
    let pa_res = pa.get("data").unwrap().get("resolved").unwrap();
    assert!(pa_res.get("evidence").is_none());
    let facts = pa_res.get("facts").unwrap().as_array().unwrap();
    assert_eq!(facts.len(), 2);
    assert_eq!(
        facts[0].get("standing").unwrap().get("type").unwrap().as_str(),
        Some("canonical")
    );
    assert!(facts[0].get("standing").unwrap().get("data").is_none());
    assert_eq!(
        facts[1].get("standing").unwrap().get("type").unwrap().as_str(),
        Some("ruled")
    );

    // PullDeltas bounds: max_commits==0, max_commits>512, from_revision>len => BadInput(1); from_revision==len => empty Ok
    for (from, max) in [(0, 0), (0, 513), (rev + 2, 10)] {
        let (status, _) = ffi_query(
            &world,
            Msg::tagged(
                "system",
                Msg::tagged(
                    "pull_deltas",
                    Msg::map(vec![
                        ("from_revision", Msg::Uint(from)),
                        ("max_commits", Msg::Uint(max)),
                    ]),
                ),
            ),
        )
        .unwrap_err();
        assert_eq!(status, AlStatus::BadInput as i32);
    }
    let empty_ok = ffi_query(
        &world,
        Msg::tagged(
            "system",
            Msg::tagged(
                "pull_deltas",
                Msg::map(vec![
                    ("from_revision", Msg::Uint(rev + 1)),
                    ("max_commits", Msg::Uint(10)),
                ]),
            ),
        ),
    )
    .unwrap();
    assert!(empty_ok.get("commits").unwrap().as_array().unwrap().is_empty());
    assert_eq!(
        empty_ok.get("next_revision").unwrap().as_u64(),
        Some(rev + 1)
    );
    assert_eq!(empty_ok.get("has_more").unwrap().as_bool(), Some(false));

    // 5. SubjectsAtPlace + CheckGate + CheckAffordance
    let at_station = ffi_query(
        &world,
        Msg::tagged(
            "system",
            Msg::tagged("subjects_at_place", Msg::map(vec![("place", Msg::s(station))])),
        ),
    )
    .unwrap();
    assert_eq!(at_station.get("subjects").unwrap().as_array().unwrap().len(), 2);

    let gate = ffi_query(
        &world,
        Msg::tagged(
            "system",
            Msg::tagged(
                "check_gate",
                Msg::map(vec![
                    ("actor", Msg::s(subj_a)),
                    (
                        "checks",
                        Msg::Array(vec![Msg::tagged(
                            "present",
                            Msg::map(vec![("at", Msg::s(station))]),
                        )]),
                    ),
                ]),
            ),
        ),
    )
    .unwrap();
    assert_eq!(gate.get("holds").unwrap().as_bool(), Some(true));

    let aff_chk = ffi_query(
        &world,
        Msg::tagged(
            "system",
            Msg::tagged(
                "check_affordance",
                Msg::map(vec![
                    ("actor", Msg::s(subj_a)),
                    ("affordance", Msg::s(&ids["aff_ping_room"])),
                ]),
            ),
        ),
    )
    .unwrap();
    assert_eq!(aff_chk.get("granted").unwrap().as_bool(), Some(true));
    assert_eq!(aff_chk.get("holds").unwrap().as_bool(), Some(true));
}

#[test]
fn declare_facts_batch_and_open_route_and_relocate_atomic() {
    let (world, ids) = standard_world();
    let subj_a = &ids["subj_a"];
    let subj_b = &ids["subj_b"];
    let station = &ids["station"];
    let bay = &ids["bay"];
    let hatch = &ids["hatch"];
    let head0 = query_head(&world);

    // 1. DeclareFactsBatch: 0 items => BadInput
    let (status, _) = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "declare_facts_batch",
            Msg::map(vec![("records", Msg::Array(vec![]))]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);

    // 65 items => BadInput
    let make_item = |i: usize| {
        Msg::map(vec![
            ("label", Msg::s(&format!("Batch {i}"))),
            (
                "key",
                Msg::tagged(
                    "economy_record",
                    Msg::map(vec![("record_id", Msg::s(&format!("rec-{i}")))]),
                ),
            ),
            ("statement", Msg::s(&format!("Statement {i}."))),
            ("standing", Msg::unit_tag("ruled")),
            ("confidence", Msg::s("believed")),
        ])
    };
    let (status, _) = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "declare_facts_batch",
            Msg::map(vec![(
                "records",
                Msg::Array((0..65).map(make_item).collect()),
            )]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);

    // >128 ops (e.g. 64 items each with witness_at + 2 deliver_to => 192 ops) => BadInput
    let op_heavy_item = |i: usize| {
        Msg::map(vec![
            ("label", Msg::s(&format!("Heavy {i}"))),
            ("statement", Msg::s(&format!("Heavy statement {i}."))),
            ("standing", Msg::unit_tag("ruled")),
            ("witness_at", Msg::s(station)),
            ("deliver_to", Msg::Array(vec![Msg::s(subj_a), Msg::s(subj_b)])),
            ("confidence", Msg::s("believed")),
        ])
    };
    let (status, _) = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "declare_facts_batch",
            Msg::map(vec![(
                "records",
                Msg::Array((0..64).map(op_heavy_item).collect()),
            )]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::BadInput as i32);
    assert_eq!(query_head(&world), head0);

    // 64 items (with <= 128 ops) commits atomically in 1 revision!
    let r = ffi_submit(
        &world,
        0,
        Msg::tagged(
            "declare_facts_batch",
            Msg::map(vec![(
                "records",
                Msg::Array((0..64).map(make_item).collect()),
            )]),
        ),
    )
    .unwrap();
    assert_eq!(r.get("resulting_revision").unwrap().as_u64(), Some(1));

    // 2. OpenRouteAndRelocate: failed relocate (subj_b already at station, wait: hatch is station->bay, so first move subj_a via OpenRouteAndRelocate, then try moving subj_a AGAIN when at bay -> fails and route stays whatever it was!)
    // Actually hatch starts CLOSED! Try OpenRouteAndRelocate for a nonexistent subject => fails and hatch stays CLOSED!
    let head1 = query_head(&world);
    let (status, _) = ffi_submit(
        &world,
        1,
        Msg::tagged(
            "open_route_and_relocate",
            Msg::map(vec![
                ("subject", Msg::s(&Uuid::new_v4().to_string())),
                ("route", Msg::s(hatch)),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::PatchRejected as i32);
    assert_eq!(query_head(&world), head1);
    // Verify hatch is still closed by checking ObserverKnowledge routes on subj_a
    let view_a = ffi_query(
        &world,
        Msg::tagged(
            "observer",
            Msg::tagged("knowledge", Msg::map(vec![("actor", Msg::s(subj_a))])),
        ),
    )
    .unwrap();
    assert_eq!(
        view_a.get("routes").unwrap().as_array().unwrap()[0]
            .get("open")
            .unwrap()
            .as_bool(),
        Some(false),
        "hatch must remain closed when OpenRouteAndRelocate fails"
    );

    // Valid OpenRouteAndRelocate opens hatch AND moves subj_a to bay in 1 revision!
    let r = ffi_submit(
        &world,
        1,
        Msg::tagged(
            "open_route_and_relocate",
            Msg::map(vec![
                ("subject", Msg::s(subj_a)),
                ("route", Msg::s(hatch)),
            ]),
        ),
    )
    .unwrap();
    assert_eq!(r.get("resulting_revision").unwrap().as_u64(), Some(2));
    let view_a = ffi_query(
        &world,
        Msg::tagged(
            "observer",
            Msg::tagged("knowledge", Msg::map(vec![("actor", Msg::s(subj_a))])),
        ),
    )
    .unwrap();
    assert_eq!(view_a.get("position").unwrap().as_uuid_str().as_deref(), Some(bay.as_str()));

    // 3. AcquireKnowledge refuses Evidenced on a Claimed fact
    // Declare one Claimed fact first
    let claim_key = format!("{}/cap/claim-1", subj_a);
    ffi_submit(
        &world,
        2,
        Msg::tagged(
            "declare_facts_batch",
            Msg::map(vec![(
                "records",
                Msg::Array(vec![Msg::map(vec![
                    ("label", Msg::s("Claimed Rep")),
                    (
                        "key",
                        Msg::tagged(
                            "reputation",
                            Msg::map(vec![
                                ("subject", Msg::s(subj_a)),
                                ("aspect", Msg::s("capability")),
                                ("event_ref", Msg::s("claim-1")),
                            ]),
                        ),
                    ),
                    ("statement", Msg::s("Alpha claims steady hands.")),
                    (
                        "standing",
                        Msg::tagged("claimed", Msg::map(vec![("by", Msg::s(subj_a))])),
                    ),
                    ("confidence", Msg::s("believed")),
                ])]),
            )]),
        ),
    )
    .unwrap();
    let claim_fact_id = query_lookup_key(&world, "aetheria.reputation", &claim_key)
        .unwrap()
        .1;
    let (status, _) = ffi_submit(
        &world,
        3,
        Msg::tagged(
            "acquire_knowledge",
            Msg::map(vec![
                ("subject", Msg::s(subj_b)),
                ("fact", Msg::s(&claim_fact_id)),
                ("source", Msg::unit_tag("evidenced")),
                ("confidence", Msg::s("certain")),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::PatchRejected as i32);

    // 4. CommunicateFact enforces can_broadcast (subj_a is in private_wire reach, subj_b is controller; try subj_a on a channel? Wait: subj_a is at bay, subj_b is at station; subj_a trying colocated? Wait: subj_a can broadcast colocated, so test subj_a broadcasting on a channel subj_a is NOT in and NOT controller of? Even simpler: subj_a is in private_wire, create a new channel with empty reach and controller=None, then subj_a cannot broadcast!)
    ffi_submit(
        &world,
        3,
        Msg::tagged(
            "declare_channel",
            Msg::map(vec![
                ("handle", Msg::s("dead_wire")),
                ("label", Msg::s("Dead Wire")),
                (
                    "reach",
                    Msg::tagged("subjects", Msg::map(vec![("members", Msg::Array(vec![]))])),
                ),
            ]),
        ),
    )
    .unwrap();
    let deltas = ffi_query(
        &world,
        Msg::tagged(
            "system",
            Msg::tagged(
                "pull_deltas",
                Msg::map(vec![
                    ("from_revision", Msg::Uint(4)),
                    ("max_commits", Msg::Uint(1)),
                ]),
            ),
        ),
    )
    .unwrap();
    let dead_wire = deltas.get("commits").unwrap().as_array().unwrap()[0]
        .get("effect")
        .unwrap()
        .get("data")
        .unwrap()
        .get("resolved")
        .unwrap()
        .get("channels")
        .unwrap()
        .as_array()
        .unwrap()[0]
        .get("entity_id")
        .unwrap()
        .as_uuid_str()
        .unwrap();
    let (status, _) = ffi_submit(
        &world,
        4,
        Msg::tagged(
            "communicate_fact",
            Msg::map(vec![
                ("speaker", Msg::s(subj_a)),
                ("fact", Msg::s(&claim_fact_id)),
                (
                    "to",
                    Msg::tagged("channel", Msg::map(vec![("id", Msg::s(&dead_wire))])),
                ),
            ]),
        ),
    )
    .unwrap_err();
    assert_eq!(status, AlStatus::PatchRejected as i32);
}

#[test]
fn null_empty_oversize_and_free_buffer_safety() {
    assert_eq!(al_abi_version(), 1);

    // Safe free no-ops
    unsafe {
        al_free_world(null_mut());
        al_free_buffer(AlBuffer {
            ptr: null_mut(),
            len: 0,
        });
        al_free_buffer(AlBuffer {
            ptr: null_mut(),
            len: 999,
        });
        let mut dummy: u8 = 7;
        al_free_buffer(AlBuffer {
            ptr: &mut dummy as *mut u8,
            len: 0,
        });
    }

    let mut out_world = null_mut();
    let mut out_buf = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };
    let mut out_err = AlBuffer {
        ptr: null_mut(),
        len: 0,
    };

    // Null output pointers
    let status = unsafe { al_create(null(), 0, null_mut(), &mut out_buf, &mut out_err) };
    assert_eq!(status, AlStatus::BadInput as i32);
    take_slot(&mut out_err);

    // Null world on submit/export/query
    assert_eq!(
        unsafe { al_submit(null_mut(), null(), 0, &mut out_buf, &mut out_err) },
        AlStatus::BadInput as i32
    );
    take_slot(&mut out_err);
    assert_eq!(
        unsafe { al_export(null_mut(), &mut out_buf, &mut out_err) },
        AlStatus::BadInput as i32
    );
    take_slot(&mut out_err);
    assert_eq!(
        unsafe { al_query(null_mut(), null(), 0, &mut out_buf, &mut out_err) },
        AlStatus::BadInput as i32
    );
    take_slot(&mut out_err);

    // Empty & oversize checks BEFORE reading pointer
    let dummy_byte: [u8; 1] = [0x80];
    let status = unsafe {
        al_create(
            dummy_byte.as_ptr(),
            1_048_577,
            &mut out_world,
            &mut out_buf,
            &mut out_err,
        )
    };
    assert_eq!(status, AlStatus::BadInput as i32);
    assert!(out_world.is_null());
    take_slot(&mut out_err);

    let status = unsafe {
        al_create(
            dummy_byte.as_ptr(),
            0,
            &mut out_world,
            &mut out_buf,
            &mut out_err,
        )
    };
    assert_eq!(status, AlStatus::BadInput as i32);
    take_slot(&mut out_err);

    // Oversize journal on al_open (> 64 MiB) BEFORE reading pointer
    let status = unsafe {
        al_open(
            dummy_byte.as_ptr(),
            67_108_865,
            dummy_byte.as_ptr(),
            1,
            &mut out_world,
            &mut out_buf,
            &mut out_err,
        )
    };
    assert_eq!(status, AlStatus::BadInput as i32);
    take_slot(&mut out_err);

    // Oversize submit & query on a live world
    let (world, _) = standard_world();
    let status = unsafe {
        al_submit(
            world.0,
            dummy_byte.as_ptr(),
            1_048_577,
            &mut out_buf,
            &mut out_err,
        )
    };
    assert_eq!(status, AlStatus::BadInput as i32);
    take_slot(&mut out_err);

    let status = unsafe {
        al_query(
            world.0,
            dummy_byte.as_ptr(),
            1_048_577,
            &mut out_buf,
            &mut out_err,
        )
    };
    assert_eq!(status, AlStatus::BadInput as i32);
    take_slot(&mut out_err);
}

#[test]
fn compacted_export_stays_under_max_journal_bytes_and_round_trips_pull_deltas() {
    let (world, ids) = standard_world();
    let mut rev = 0u64;

    // Create an active commitment paired with an order-bearing Act so we verify retained-act preamble.
    let order_bytes = b"contract-order-envelope-v1".to_vec();
    let r_act = ffi_submit(
        &world,
        rev,
        Msg::tagged(
            "act",
            Msg::map(vec![
                ("actor", Msg::s(&ids["subj_a"])),
                ("affordance", Msg::s(&ids["aff_issue_order"])),
                ("order_payload", Msg::Bin(order_bytes.clone())),
            ]),
        ),
    )
    .unwrap();
    rev = r_act.get("resulting_revision").unwrap().as_u64().unwrap();

    let r_cc = ffi_submit(
        &world,
        rev,
        Msg::tagged(
            "create_commitment",
            Msg::map(vec![
                ("subject", Msg::s(&ids["subj_a"])),
                ("counterparty", Msg::s(&ids["subj_b"])),
                ("kind", Msg::s("obligation")),
                ("due", Msg::Uint(50_000)),
                ("checks", Msg::Array(vec![])),
                ("statement", Msg::s("commitment:compacted-active")),
            ]),
        ),
    )
    .unwrap();
    rev = r_cc.get("resulting_revision").unwrap().as_u64().unwrap();

    // Push past the 16 MiB v1 compaction trigger with ~2,200 4 KiB order commits (~19+ MiB raw v1).
    let mut big_payload = vec![0u8; 4096];
    for i in 0..2_200u32 {
        big_payload[0..4].copy_from_slice(&i.to_le_bytes());
        let r = ffi_submit(
            &world,
            rev,
            Msg::tagged(
                "act",
                Msg::map(vec![
                    ("actor", Msg::s(&ids["subj_a"])),
                    ("affordance", Msg::s(&ids["aff_issue_order"])),
                    ("order_payload", Msg::Bin(big_payload.clone())),
                ]),
            ),
        )
        .unwrap();
        rev = r.get("resulting_revision").unwrap().as_u64().unwrap();
        if i % 250 == 249 {
            let rt = ffi_submit(
                &world,
                rev,
                Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(1))])),
            )
            .unwrap();
            rev = rt.get("resulting_revision").unwrap().as_u64().unwrap();
        }
    }

    let compacted = ffi_export(&world).expect("compacted export succeeds");
    assert!(
        compacted.len() < 1_048_576,
        "compacted export should shrink >19 MiB v1 journal well under 1 MiB, got {} bytes",
        compacted.len()
    );
    let (full_rev, full_digest) = query_head(&world);
    assert_eq!(full_rev, rev);

    let expected_meta = Msg::map(vec![(
        "expected_head",
        Msg::map(vec![
            ("revision", Msg::Uint(full_rev)),
            ("state_digest", Msg::s(&full_digest)),
        ]),
    )]);
    let (reopened, head) = ffi_open(&compacted, &expected_meta).expect("compacted journal opens");
    assert_eq!(head.get("revision").unwrap().as_u64(), Some(full_rev));
    assert_eq!(
        head.get("state_digest").unwrap().as_str(),
        Some(full_digest.as_str())
    );
    assert_eq!(head.get("time_advance_count").unwrap().as_u64(), Some(8));

    // PullDeltas paginates cleanly with max_commits=1 from rev 0 through head + 1,
    // and preserves original created_at_revision=2 on the active commitment!
    let mut cursor = 0u64;
    let mut saw_world_created = false;
    let mut saw_retained_act = false;
    let mut saw_preserved_commitment_rev = false;
    let mut pulled_count = 0usize;
    let mut last_rev = None;
    loop {
        let batch = ffi_query(
            &reopened,
            Msg::tagged(
                "system",
                Msg::tagged(
                    "pull_deltas",
                    Msg::map(vec![
                        ("from_revision", Msg::Uint(cursor)),
                        ("max_commits", Msg::Uint(1)),
                    ]),
                ),
            ),
        )
        .unwrap();
        let commits = batch.get("commits").unwrap().as_array().unwrap();
        assert_eq!(commits.len(), 1);
        let c_rev = commits[0].get("revision").unwrap().as_u64().unwrap();
        if let Some(prev) = last_rev {
            assert_eq!(c_rev, prev + 1, "preamble revisions must be strictly contiguous");
        }
        last_rev = Some(c_rev);
        let eff = commits[0].get("effect").unwrap();
        let eff_type = eff.get("type").unwrap().as_str().unwrap();
        if pulled_count == 0 {
            assert_eq!(eff_type, "world_created");
            saw_world_created = true;
        } else if eff_type == "acted" {
            saw_retained_act = true;
        } else if eff_type == "patch_admitted" {
            let ops = eff
                .get("data")
                .unwrap()
                .get("resolved")
                .unwrap()
                .get("operations")
                .unwrap()
                .as_array()
                .unwrap();
            for op in ops {
                if op.get("type").and_then(Msg::as_str) == Some("create_commitment") {
                    assert_eq!(
                        op.get("data")
                            .and_then(|d| d.get("created_at_revision"))
                            .and_then(Msg::as_u64),
                        Some(2),
                        "active commitment must preserve original creation revision 2 across compaction"
                    );
                    saw_preserved_commitment_rev = true;
                }
            }
        }
        pulled_count += 1;
        cursor = batch.get("next_revision").unwrap().as_u64().unwrap();
        if !batch.get("has_more").unwrap().as_bool().unwrap() {
            break;
        }
    }
    assert!(saw_world_created);
    assert!(saw_retained_act);
    assert!(saw_preserved_commitment_rev);
    assert_eq!(cursor, full_rev + 1);

    // PullArchivedOrders paginates cleanly through all pre-checkpoint historical orders!
    let mut arch_cursor = 0u64;
    let mut arch_total = 0usize;
    loop {
        let abatch = ffi_query(
            &reopened,
            Msg::tagged(
                "system",
                Msg::tagged(
                    "pull_archived_orders",
                    Msg::map(vec![
                        ("from_index", Msg::Uint(arch_cursor)),
                        ("max_items", Msg::Uint(256)),
                    ]),
                ),
            ),
        )
        .unwrap();
        let items = abatch.get("items").unwrap().as_array().unwrap();
        arch_total += items.len();
        arch_cursor = abatch.get("next_index").unwrap().as_u64().unwrap();
        if !abatch.get("has_more").unwrap().as_bool().unwrap() {
            break;
        }
    }
    // 2,000 orders before the 8th advance_time are archived; the last 200 are current-tick retained.
    assert_eq!(arch_total, 2_000);
    assert_eq!(arch_cursor, 2_000);

    // Submitting a new commit after reopening compacted journal matches original state digest.
    let r_orig = ffi_submit(
        &world,
        full_rev,
        Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(5))])),
    )
    .unwrap();
    let r_reop = ffi_submit(
        &reopened,
        full_rev,
        Msg::tagged("advance_time", Msg::map(vec![("minutes", Msg::Uint(5))])),
    )
    .unwrap();
    assert_eq!(
        r_orig.get("resulting_state_digest"),
        r_reop.get("resulting_state_digest")
    );
    assert_eq!(r_orig.get("commit_digest"), r_reop.get("commit_digest"));
}
