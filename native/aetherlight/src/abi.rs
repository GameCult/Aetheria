//! In-process C ABI (`aetherlight.abi.v1`) over the synchronous Aetherlight world kernel.
//!
//! Exposes 8 `#[unsafe(no_mangle)] extern "C"` exports backed by boxed-slice `AlBuffer`s
//! and an opaque `!Sync` `*mut AlWorld` handle.

use crate::action::{self, ActionMismatch};
use crate::clock::{FictionalMinutes, TickMinutes};
use crate::docs::DocKey;
use crate::grammar::{GrammarBinding, GrammarVerb, RenderPath};
use crate::patch::{
    self, AccessKind, AffordanceDeclaration, AffordanceKindName, Audience, AudienceRef, AudienceSpec,
    AuthoredSource, AuthorityGrantRef, AuthorityKindName, AuthorityTarget, AuthorityTargetRef,
    BoundPrecondition, Bounds, ChannelDeclaration, CommitmentKey, CommitmentKind, ComponentOp,
    ComponentOpKind, Confidence, Cost, Declaration, DependencyRef, DependencyTarget, DraftHandle,
    EffectSlot, EntityDeclaration, EntityKind, EvidenceRef, FactDeclaration,
    FactStanding, FactStandingRef, GrievanceKindName, ImportKey, KnowledgeSource, OfficeName,
    OutcomeBand, PatchDecodeError, Precondition, PreconditionRef, PressureMagnitude,
    PressureSource, PressureSourceRef, Quantity, Reach, ReachRef, Ref, RefKind, ResolvedOp,
    ResolvedPatch, Role, RoleSpec, RouteDeclaration, SubjectDeclaration,
};
use crate::{
    AffordanceId, AuthenticatedCaller, AuthorityGrant, CallerId, CommandBody, CommandEnvelope,
    CommandId, CreateWorld, DecisionInvocation, EdgeId, EntityId, EventId, FavorSnapshot,
    ImportKeyOwner, KernelError, Magnitude, Mismatch, PrincipalId, ProposedEffect, RoleBinding,
    Statement, SubjectId, SubjectKind, Target, WorldCommit, WorldEffect, WorldId, WorldKernel,
};
use serde::de::{
    self, DeserializeOwned, DeserializeSeed, EnumAccess, MapAccess, SeqAccess, VariantAccess,
    Visitor,
};
use serde::{Deserialize, Deserializer, Serialize};
use std::cell::Cell;
use std::collections::{BTreeMap, BTreeSet, HashSet};
use std::fmt;
use std::io::Cursor;
use std::marker::PhantomData;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::ptr::{null_mut, slice_from_raw_parts_mut};

pub const ABI_VERSION: u32 = 1;
pub const MAX_FRAME_BYTES: usize = 1_048_576;
pub const MAX_JOURNAL_BYTES: usize = 67_108_864;
pub const MAX_DELTA_BATCH: usize = 512;
const MAX_FRAME_DEPTH: usize = 32;
const MAX_CUSTODY_SUBJECT_KEY_BYTES: usize = 192;
const MAX_REPUTATION_EVENT_REF_BYTES: usize = 159;

/// Owned byte buffer returned across the C ABI.
///
/// Empty buffers have `ptr == null_mut()` and `len == 0`.
/// Non-empty buffers own a leaked `Box<[u8]>` and MUST be freed by `al_free_buffer`.
#[repr(C)]
pub struct AlBuffer {
    pub ptr: *mut u8,
    pub len: usize,
}

impl AlBuffer {
    fn empty() -> Self {
        Self {
            ptr: null_mut(),
            len: 0,
        }
    }

    fn from_vec(bytes: Vec<u8>) -> Self {
        if bytes.is_empty() {
            return Self::empty();
        }
        let mut boxed = bytes.into_boxed_slice();
        let out = Self {
            ptr: boxed.as_mut_ptr(),
            len: boxed.len(),
        };
        std::mem::forget(boxed);
        out
    }
}

/// Opaque single-threaded world handle (`!Sync`).
pub struct AlWorld {
    kernel: WorldKernel,
    poisoned: bool,
    _not_sync: PhantomData<Cell<()>>,
}

#[repr(i32)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AlStatus {
    Ok = 0,
    BadInput = 1,
    NotCanonical = 2,
    PatchRejected = 3,
    ActionRejected = 4,
    RevisionMismatch = 5,
    AffordanceDenied = 6,
    Unauthorized = 7,
    CorruptJournal = 8,
    UnsupportedSchema = 9,
    HeadMismatch = 10,
    UnknownEntity = 11,
    Poisoned = 12,
    Panic = 13,
    InternalInvariant = 14,
}

impl AlStatus {
    fn code(self) -> &'static str {
        match self {
            Self::Ok => "ok",
            Self::BadInput => "bad_input",
            Self::NotCanonical => "not_canonical",
            Self::PatchRejected => "patch_rejected",
            Self::ActionRejected => "action_rejected",
            Self::RevisionMismatch => "revision_mismatch",
            Self::AffordanceDenied => "affordance_denied",
            Self::Unauthorized => "unauthorized",
            Self::CorruptJournal => "corrupt_journal",
            Self::UnsupportedSchema => "unsupported_schema",
            Self::HeadMismatch => "head_mismatch",
            Self::UnknownEntity => "unknown_entity",
            Self::Poisoned => "poisoned",
            Self::Panic => "panic",
            Self::InternalInvariant => "internal_invariant",
        }
    }
}

pub(crate) mod bin_bytes {
    use serde::Serializer;

    pub(crate) fn serialize<S: Serializer>(
        value: &[u8],
        serializer: S,
    ) -> Result<S::Ok, S::Error> {
        serializer.serialize_bytes(value)
    }
}

pub(crate) mod opt_bin_bytes {
    use serde::de::Visitor;
    use serde::{Deserializer, Serializer};
    use std::fmt;

    pub(crate) fn serialize<S: Serializer>(
        value: &Option<Vec<u8>>,
        serializer: S,
    ) -> Result<S::Ok, S::Error> {
        match value {
            Some(bytes) => serializer.serialize_bytes(bytes),
            None => serializer.serialize_none(),
        }
    }

    struct BinVisitor;

    impl<'de> Visitor<'de> for BinVisitor {
        type Value = Vec<u8>;

        fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
            formatter.write_str("MessagePack bin bytes")
        }

        fn visit_bytes<E: serde::de::Error>(self, v: &[u8]) -> Result<Self::Value, E> {
            Ok(v.to_vec())
        }

        fn visit_byte_buf<E: serde::de::Error>(self, v: Vec<u8>) -> Result<Self::Value, E> {
            Ok(v)
        }
    }

    struct OptBinVisitor;

    impl<'de> Visitor<'de> for OptBinVisitor {
        type Value = Option<Vec<u8>>;

        fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
            formatter.write_str("optional MessagePack bin bytes")
        }

        fn visit_none<E: serde::de::Error>(self) -> Result<Self::Value, E> {
            Ok(None)
        }

        fn visit_unit<E: serde::de::Error>(self) -> Result<Self::Value, E> {
            Ok(None)
        }

        fn visit_some<D: Deserializer<'de>>(self, deserializer: D) -> Result<Self::Value, D::Error> {
            deserializer.deserialize_byte_buf(BinVisitor).map(Some)
        }

        fn visit_bytes<E: serde::de::Error>(self, v: &[u8]) -> Result<Self::Value, E> {
            Ok(Some(v.to_vec()))
        }

        fn visit_byte_buf<E: serde::de::Error>(self, v: Vec<u8>) -> Result<Self::Value, E> {
            Ok(Some(v))
        }
    }

    pub(crate) fn deserialize<'de, D: Deserializer<'de>>(
        deserializer: D,
    ) -> Result<Option<Vec<u8>>, D::Error> {
        deserializer.deserialize_option(OptBinVisitor)
    }
}

#[derive(Serialize)]
struct ErrorDto {
    status: i32,
    code: &'static str,
    message: String,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    patch_mismatches: Vec<Mismatch>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    action_mismatches: Vec<ActionMismatchDto>,
}

struct AbiError {
    status: AlStatus,
    message: String,
    patch_mismatches: Vec<Mismatch>,
    action_mismatches: Vec<ActionMismatchDto>,
}

impl AbiError {
    fn new(status: AlStatus, message: impl Into<String>) -> Self {
        Self {
            status,
            message: message.into(),
            patch_mismatches: Vec::new(),
            action_mismatches: Vec::new(),
        }
    }
}

impl From<KernelError> for AbiError {
    fn from(error: KernelError) -> Self {
        match error {
            KernelError::EmptyTitle => AbiError::new(AlStatus::BadInput, error.to_string()),
            KernelError::EmptyPrincipal => AbiError::new(AlStatus::BadInput, error.to_string()),
            KernelError::PatchRejected(mismatches) => Self {
                status: AlStatus::PatchRejected,
                message: format!("patch rejected ({} mismatch(es))", mismatches.len()),
                patch_mismatches: mismatches,
                action_mismatches: Vec::new(),
            },
            KernelError::ActionRejected(mismatches) => {
                let dtos: Vec<ActionMismatchDto> =
                    mismatches.into_iter().map(ActionMismatchDto::from).collect();
                Self {
                    status: AlStatus::ActionRejected,
                    message: format!("action rejected ({} mismatch(es))", dtos.len()),
                    patch_mismatches: Vec::new(),
                    action_mismatches: dtos,
                }
            }
            KernelError::WorldMismatch => AbiError::new(AlStatus::BadInput, error.to_string()),
            KernelError::AuthenticationMismatch | KernelError::Unauthorized => {
                AbiError::new(AlStatus::Unauthorized, error.to_string())
            }
            KernelError::AffordanceDenied => {
                AbiError::new(AlStatus::AffordanceDenied, error.to_string())
            }
            KernelError::RevisionMismatch { .. } => {
                AbiError::new(AlStatus::RevisionMismatch, error.to_string())
            }
            KernelError::Serialization(msg) => AbiError::new(AlStatus::BadInput, msg),
            KernelError::CorruptJournal(msg) => AbiError::new(AlStatus::CorruptJournal, msg),
            KernelError::UnsupportedSchema { .. } => {
                AbiError::new(AlStatus::UnsupportedSchema, error.to_string())
            }
            KernelError::Invariant(msg) => AbiError::new(AlStatus::InternalInvariant, msg),
        }
    }
}

impl From<PatchDecodeError> for AbiError {
    fn from(error: PatchDecodeError) -> Self {
        let msg = match error {
            PatchDecodeError::TooManyDeclarations { count } => {
                format!("patch exceeds declaration cap ({count})")
            }
            PatchDecodeError::TooManyOperations { count } => {
                format!("patch exceeds operation cap ({count})")
            }
            PatchDecodeError::TooManyEvidence { count } => {
                format!("patch exceeds evidence cap ({count})")
            }
        };
        AbiError::new(AlStatus::BadInput, msg)
    }
}

unsafe fn write_out_buf(slot: *mut AlBuffer, bytes: Vec<u8>) {
    if !slot.is_null() {
        unsafe {
            *slot = AlBuffer::from_vec(bytes);
        }
    }
}

unsafe fn zero_out_buf(slot: *mut AlBuffer) {
    if !slot.is_null() {
        unsafe {
            *slot = AlBuffer::empty();
        }
    }
}

unsafe fn write_err(out_err: *mut AlBuffer, error: AbiError) -> i32 {
    let status = error.status;
    let dto = ErrorDto {
        status: status as i32,
        code: status.code(),
        message: error.message,
        patch_mismatches: error.patch_mismatches,
        action_mismatches: error.action_mismatches,
    };
    if let Ok(bytes) = rmp_serde::to_vec_named(&dto) {
        unsafe {
            write_out_buf(out_err, bytes);
        }
    }
    status as i32
}

unsafe fn checked_input_slice<'a>(
    ptr: *const u8,
    len: usize,
    max_len: usize,
    label: &str,
) -> Result<&'a [u8], AbiError> {
    if ptr.is_null() || len == 0 {
        return Err(AbiError::new(
            AlStatus::BadInput,
            format!("{label} pointer is null or empty"),
        ));
    }
    if len > max_len {
        return Err(AbiError::new(
            AlStatus::BadInput,
            format!("{label} length {len} exceeds limit {max_len}"),
        ));
    }
    Ok(unsafe { std::slice::from_raw_parts(ptr, len) })
}

// ============================================================================
// Zero-dep MessagePack frame pre-scanner and recursive MapOnlyDe
// ============================================================================

struct MsgPackScanner<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> MsgPackScanner<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, pos: 0 }
    }

    fn read_u8(&mut self) -> Result<u8, AbiError> {
        let b = *self
            .bytes
            .get(self.pos)
            .ok_or_else(|| AbiError::new(AlStatus::BadInput, "truncated MessagePack frame"))?;
        self.pos += 1;
        Ok(b)
    }

    fn read_exact(&mut self, n: usize) -> Result<&'a [u8], AbiError> {
        let end = self
            .pos
            .checked_add(n)
            .ok_or_else(|| AbiError::new(AlStatus::BadInput, "MessagePack length overflow"))?;
        if end > self.bytes.len() {
            return Err(AbiError::new(
                AlStatus::BadInput,
                "truncated MessagePack payload",
            ));
        }
        let slice = &self.bytes[self.pos..end];
        self.pos = end;
        Ok(slice)
    }

    fn read_u16(&mut self) -> Result<u16, AbiError> {
        let s = self.read_exact(2)?;
        Ok(u16::from_be_bytes([s[0], s[1]]))
    }

    fn read_u32(&mut self) -> Result<u32, AbiError> {
        let s = self.read_exact(4)?;
        Ok(u32::from_be_bytes([s[0], s[1], s[2], s[3]]))
    }

    fn read_str(&mut self, len: usize) -> Result<&'a str, AbiError> {
        let raw = self.read_exact(len)?;
        std::str::from_utf8(raw)
            .map_err(|_| AbiError::new(AlStatus::BadInput, "invalid UTF-8 string in MessagePack"))
    }

    fn read_map_key(&mut self) -> Result<&'a str, AbiError> {
        let marker = self.read_u8()?;
        let len = match marker {
            0xa0..=0xbf => usize::from(marker & 0x1f),
            0xd9 => usize::from(self.read_u8()?),
            0xda => usize::from(self.read_u16()?),
            0xdb => usize::try_from(self.read_u32()?)
                .map_err(|_| AbiError::new(AlStatus::BadInput, "string length overflow"))?,
            _ => {
                return Err(AbiError::new(
                    AlStatus::NotCanonical,
                    "MessagePack map key must be a UTF-8 string",
                ));
            }
        };
        self.read_str(len)
    }

    fn scan_value(&mut self, depth: usize, out: &mut Vec<u8>) -> Result<(), AbiError> {
        let start = self.pos;
        let marker = self.read_u8()?;
        match marker {
            0x00..=0x7f | 0xc0 | 0xc2 | 0xc3 | 0xe0..=0xff => {
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xc1 => Err(AbiError::new(
                AlStatus::BadInput,
                "invalid MessagePack never-used marker 0xc1",
            )),
            0xcc | 0xd0 => {
                self.read_exact(1)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xcd | 0xd1 | 0xd4 => {
                self.read_exact(2)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xd5 => {
                self.read_exact(3)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xca | 0xce | 0xd2 => {
                self.read_exact(4)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xd6 => {
                self.read_exact(5)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xcb | 0xcf | 0xd3 => {
                self.read_exact(8)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xd7 => {
                self.read_exact(9)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xd8 => {
                self.read_exact(17)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xa0..=0xbf => {
                self.read_str(usize::from(marker & 0x1f))?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xd9 => {
                let len = usize::from(self.read_u8()?);
                self.read_str(len)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xda => {
                let len = usize::from(self.read_u16()?);
                self.read_str(len)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xdb => {
                let len = usize::try_from(self.read_u32()?)
                    .map_err(|_| AbiError::new(AlStatus::BadInput, "string length overflow"))?;
                self.read_str(len)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xc4 => {
                let len = usize::from(self.read_u8()?);
                self.read_exact(len)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xc5 => {
                let len = usize::from(self.read_u16()?);
                self.read_exact(len)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xc6 => {
                let len = usize::try_from(self.read_u32()?)
                    .map_err(|_| AbiError::new(AlStatus::BadInput, "bin length overflow"))?;
                self.read_exact(len)?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xc7 => {
                let len = usize::from(self.read_u8()?);
                self.read_exact(len.saturating_add(1))?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xc8 => {
                let len = usize::from(self.read_u16()?);
                self.read_exact(len.saturating_add(1))?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0xc9 => {
                let len = usize::try_from(self.read_u32()?)
                    .map_err(|_| AbiError::new(AlStatus::BadInput, "ext length overflow"))?;
                self.read_exact(len.saturating_add(1))?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                Ok(())
            }
            0x90..=0x9f => {
                out.extend_from_slice(&self.bytes[start..self.pos]);
                self.scan_array(usize::from(marker & 0x0f), depth + 1, out)
            }
            0xdc => {
                let len = usize::from(self.read_u16()?);
                out.extend_from_slice(&self.bytes[start..self.pos]);
                self.scan_array(len, depth + 1, out)
            }
            0xdd => {
                let len = usize::try_from(self.read_u32()?)
                    .map_err(|_| AbiError::new(AlStatus::BadInput, "array length overflow"))?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                self.scan_array(len, depth + 1, out)
            }
            0x80..=0x8f => {
                out.extend_from_slice(&self.bytes[start..self.pos]);
                self.scan_map(usize::from(marker & 0x0f), depth + 1, out)
            }
            0xde => {
                let len = usize::from(self.read_u16()?);
                out.extend_from_slice(&self.bytes[start..self.pos]);
                self.scan_map(len, depth + 1, out)
            }
            0xdf => {
                let len = usize::try_from(self.read_u32()?)
                    .map_err(|_| AbiError::new(AlStatus::BadInput, "map length overflow"))?;
                out.extend_from_slice(&self.bytes[start..self.pos]);
                self.scan_map(len, depth + 1, out)
            }
        }
    }

    fn scan_array(
        &mut self,
        len: usize,
        next_depth: usize,
        out: &mut Vec<u8>,
    ) -> Result<(), AbiError> {
        if next_depth > MAX_FRAME_DEPTH {
            return Err(AbiError::new(
                AlStatus::BadInput,
                "MessagePack nesting depth exceeds 32",
            ));
        }
        if len > self.bytes.len() - self.pos {
            return Err(AbiError::new(
                AlStatus::BadInput,
                "MessagePack array length exceeds remaining bytes",
            ));
        }
        for _ in 0..len {
            self.scan_value(next_depth, out)?;
        }
        Ok(())
    }

    fn scan_map(
        &mut self,
        len: usize,
        next_depth: usize,
        out: &mut Vec<u8>,
    ) -> Result<(), AbiError> {
        if next_depth > MAX_FRAME_DEPTH {
            return Err(AbiError::new(
                AlStatus::BadInput,
                "MessagePack nesting depth exceeds 32",
            ));
        }
        if len.saturating_mul(2) > self.bytes.len() - self.pos {
            return Err(AbiError::new(
                AlStatus::BadInput,
                "MessagePack map length exceeds remaining bytes",
            ));
        }
        let mut keys = HashSet::with_capacity(len);
        let mut entries = Vec::with_capacity(len);
        let mut values_buf = Vec::new();
        let mut type_idx: Option<usize> = None;
        for idx in 0..len {
            let key_start = self.pos;
            let key = self.read_map_key()?;
            let key_end = self.pos;
            if !keys.insert(key) {
                return Err(AbiError::new(
                    AlStatus::NotCanonical,
                    format!("duplicate MessagePack map key '{key}'"),
                ));
            }
            if key == "type" {
                type_idx = Some(idx);
            }
            let val_start = values_buf.len();
            self.scan_value(next_depth, &mut values_buf)?;
            let val_end = values_buf.len();
            entries.push((key_start, key_end, val_start, val_end));
        }
        if let Some(t_idx) = type_idx {
            let (ks, ke, vs, ve) = entries[t_idx];
            out.extend_from_slice(&self.bytes[ks..ke]);
            out.extend_from_slice(&values_buf[vs..ve]);
        }
        for (idx, (ks, ke, vs, ve)) in entries.into_iter().enumerate() {
            if Some(idx) == type_idx {
                continue;
            }
            out.extend_from_slice(&self.bytes[ks..ke]);
            out.extend_from_slice(&values_buf[vs..ve]);
        }
        Ok(())
    }
}

fn validate_and_normalize_msgpack_frame(bytes: &[u8]) -> Result<Vec<u8>, AbiError> {
    let mut scanner = MsgPackScanner::new(bytes);
    let mut normalized = Vec::with_capacity(bytes.len());
    scanner.scan_value(0, &mut normalized)?;
    if scanner.pos != bytes.len() {
        return Err(AbiError::new(
            AlStatus::NotCanonical,
            "trailing bytes after MessagePack frame",
        ));
    }
    Ok(normalized)
}

/// Recursive `Deserializer` wrapper forcing every `deserialize_struct` (including
/// nested structs and enum variant payloads) through `deserialize_map`, rejecting
/// array-encoded structs at any depth.
struct MapOnlyDe<D>(D);

struct MapOnlyVisitor<V>(V);

struct StructMapOnlyVisitor<V>(V);

struct MapOnlyMapAccess<A>(A);

struct MapOnlySeqAccess<A>(A);

struct MapOnlyEnumAccess<A>(A);

struct MapOnlyVariantAccess<A>(A);

struct MapOnlySeed<S>(S);

const ARRAY_STRUCT_ERR: &str = "array-encoded struct is not canonical; named map required";

impl<'de, V: Visitor<'de>> Visitor<'de> for StructMapOnlyVisitor<V> {
    type Value = V::Value;

    fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.0.expecting(formatter)
    }

    fn visit_map<A: MapAccess<'de>>(self, map: A) -> Result<Self::Value, A::Error> {
        self.0.visit_map(MapOnlyMapAccess(map))
    }

    fn visit_seq<A: SeqAccess<'de>>(self, _seq: A) -> Result<Self::Value, A::Error> {
        Err(de::Error::custom(ARRAY_STRUCT_ERR))
    }
}

impl<'de, V: Visitor<'de>> Visitor<'de> for MapOnlyVisitor<V> {
    type Value = V::Value;

    fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.0.expecting(formatter)
    }

    fn visit_bool<E: de::Error>(self, v: bool) -> Result<Self::Value, E> {
        self.0.visit_bool(v)
    }

    fn visit_i8<E: de::Error>(self, v: i8) -> Result<Self::Value, E> {
        self.0.visit_i8(v)
    }

    fn visit_i16<E: de::Error>(self, v: i16) -> Result<Self::Value, E> {
        self.0.visit_i16(v)
    }

    fn visit_i32<E: de::Error>(self, v: i32) -> Result<Self::Value, E> {
        self.0.visit_i32(v)
    }

    fn visit_i64<E: de::Error>(self, v: i64) -> Result<Self::Value, E> {
        self.0.visit_i64(v)
    }

    fn visit_i128<E: de::Error>(self, v: i128) -> Result<Self::Value, E> {
        self.0.visit_i128(v)
    }

    fn visit_u8<E: de::Error>(self, v: u8) -> Result<Self::Value, E> {
        self.0.visit_u8(v)
    }

    fn visit_u16<E: de::Error>(self, v: u16) -> Result<Self::Value, E> {
        self.0.visit_u16(v)
    }

    fn visit_u32<E: de::Error>(self, v: u32) -> Result<Self::Value, E> {
        self.0.visit_u32(v)
    }

    fn visit_u64<E: de::Error>(self, v: u64) -> Result<Self::Value, E> {
        self.0.visit_u64(v)
    }

    fn visit_u128<E: de::Error>(self, v: u128) -> Result<Self::Value, E> {
        self.0.visit_u128(v)
    }

    fn visit_f32<E: de::Error>(self, v: f32) -> Result<Self::Value, E> {
        self.0.visit_f32(v)
    }

    fn visit_f64<E: de::Error>(self, v: f64) -> Result<Self::Value, E> {
        self.0.visit_f64(v)
    }

    fn visit_char<E: de::Error>(self, v: char) -> Result<Self::Value, E> {
        self.0.visit_char(v)
    }

    fn visit_str<E: de::Error>(self, v: &str) -> Result<Self::Value, E> {
        self.0.visit_str(v)
    }

    fn visit_borrowed_str<E: de::Error>(self, v: &'de str) -> Result<Self::Value, E> {
        self.0.visit_borrowed_str(v)
    }

    fn visit_string<E: de::Error>(self, v: String) -> Result<Self::Value, E> {
        self.0.visit_string(v)
    }

    fn visit_bytes<E: de::Error>(self, v: &[u8]) -> Result<Self::Value, E> {
        self.0.visit_bytes(v)
    }

    fn visit_borrowed_bytes<E: de::Error>(self, v: &'de [u8]) -> Result<Self::Value, E> {
        self.0.visit_borrowed_bytes(v)
    }

    fn visit_byte_buf<E: de::Error>(self, v: Vec<u8>) -> Result<Self::Value, E> {
        self.0.visit_byte_buf(v)
    }

    fn visit_none<E: de::Error>(self) -> Result<Self::Value, E> {
        self.0.visit_none()
    }

    fn visit_some<D: Deserializer<'de>>(self, deserializer: D) -> Result<Self::Value, D::Error> {
        self.0.visit_some(MapOnlyDe(deserializer))
    }

    fn visit_unit<E: de::Error>(self) -> Result<Self::Value, E> {
        self.0.visit_unit()
    }

    fn visit_newtype_struct<D: Deserializer<'de>>(
        self,
        deserializer: D,
    ) -> Result<Self::Value, D::Error> {
        self.0.visit_newtype_struct(MapOnlyDe(deserializer))
    }

    fn visit_seq<A: SeqAccess<'de>>(self, seq: A) -> Result<Self::Value, A::Error> {
        self.0.visit_seq(MapOnlySeqAccess(seq))
    }

    fn visit_map<A: MapAccess<'de>>(self, map: A) -> Result<Self::Value, A::Error> {
        self.0.visit_map(MapOnlyMapAccess(map))
    }

    fn visit_enum<A: EnumAccess<'de>>(self, data: A) -> Result<Self::Value, A::Error> {
        self.0.visit_enum(MapOnlyEnumAccess(data))
    }
}

impl<'de, S: DeserializeSeed<'de>> DeserializeSeed<'de> for MapOnlySeed<S> {
    type Value = S::Value;

    fn deserialize<D: Deserializer<'de>>(self, deserializer: D) -> Result<Self::Value, D::Error> {
        self.0.deserialize(MapOnlyDe(deserializer))
    }
}

impl<'de, A: MapAccess<'de>> MapAccess<'de> for MapOnlyMapAccess<A> {
    type Error = A::Error;

    fn next_key_seed<K: DeserializeSeed<'de>>(
        &mut self,
        seed: K,
    ) -> Result<Option<K::Value>, Self::Error> {
        self.0.next_key_seed(MapOnlySeed(seed))
    }

    fn next_value_seed<V: DeserializeSeed<'de>>(
        &mut self,
        seed: V,
    ) -> Result<V::Value, Self::Error> {
        self.0.next_value_seed(MapOnlySeed(seed))
    }

    fn next_entry_seed<K: DeserializeSeed<'de>, V: DeserializeSeed<'de>>(
        &mut self,
        kseed: K,
        vseed: V,
    ) -> Result<Option<(K::Value, V::Value)>, Self::Error> {
        self.0
            .next_entry_seed(MapOnlySeed(kseed), MapOnlySeed(vseed))
    }

    fn size_hint(&self) -> Option<usize> {
        self.0.size_hint()
    }
}

impl<'de, A: SeqAccess<'de>> SeqAccess<'de> for MapOnlySeqAccess<A> {
    type Error = A::Error;

    fn next_element_seed<T: DeserializeSeed<'de>>(
        &mut self,
        seed: T,
    ) -> Result<Option<T::Value>, Self::Error> {
        self.0.next_element_seed(MapOnlySeed(seed))
    }

    fn size_hint(&self) -> Option<usize> {
        self.0.size_hint()
    }
}

impl<'de, A: EnumAccess<'de>> EnumAccess<'de> for MapOnlyEnumAccess<A> {
    type Error = A::Error;
    type Variant = MapOnlyVariantAccess<A::Variant>;

    fn variant_seed<V: DeserializeSeed<'de>>(
        self,
        seed: V,
    ) -> Result<(V::Value, Self::Variant), Self::Error> {
        let (val, variant) = self.0.variant_seed(MapOnlySeed(seed))?;
        Ok((val, MapOnlyVariantAccess(variant)))
    }
}

impl<'de, A: VariantAccess<'de>> VariantAccess<'de> for MapOnlyVariantAccess<A> {
    type Error = A::Error;

    fn unit_variant(self) -> Result<(), Self::Error> {
        self.0.unit_variant()
    }

    fn newtype_variant_seed<T: DeserializeSeed<'de>>(
        self,
        seed: T,
    ) -> Result<T::Value, Self::Error> {
        self.0.newtype_variant_seed(MapOnlySeed(seed))
    }

    fn tuple_variant<V: Visitor<'de>>(
        self,
        len: usize,
        visitor: V,
    ) -> Result<V::Value, Self::Error> {
        self.0.tuple_variant(len, MapOnlyVisitor(visitor))
    }

    fn struct_variant<V: Visitor<'de>>(
        self,
        fields: &'static [&'static str],
        visitor: V,
    ) -> Result<V::Value, Self::Error> {
        self.0.struct_variant(fields, StructMapOnlyVisitor(visitor))
    }
}

impl<'de, D: Deserializer<'de>> Deserializer<'de> for MapOnlyDe<D> {
    type Error = D::Error;

    fn deserialize_any<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_any(MapOnlyVisitor(visitor))
    }

    fn deserialize_bool<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_bool(MapOnlyVisitor(visitor))
    }

    fn deserialize_i8<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_i8(MapOnlyVisitor(visitor))
    }

    fn deserialize_i16<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_i16(MapOnlyVisitor(visitor))
    }

    fn deserialize_i32<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_i32(MapOnlyVisitor(visitor))
    }

    fn deserialize_i64<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_i64(MapOnlyVisitor(visitor))
    }

    fn deserialize_i128<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_i128(MapOnlyVisitor(visitor))
    }

    fn deserialize_u8<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_u8(MapOnlyVisitor(visitor))
    }

    fn deserialize_u16<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_u16(MapOnlyVisitor(visitor))
    }

    fn deserialize_u32<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_u32(MapOnlyVisitor(visitor))
    }

    fn deserialize_u64<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_u64(MapOnlyVisitor(visitor))
    }

    fn deserialize_u128<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_u128(MapOnlyVisitor(visitor))
    }

    fn deserialize_f32<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_f32(MapOnlyVisitor(visitor))
    }

    fn deserialize_f64<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_f64(MapOnlyVisitor(visitor))
    }

    fn deserialize_char<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_char(MapOnlyVisitor(visitor))
    }

    fn deserialize_str<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_str(MapOnlyVisitor(visitor))
    }

    fn deserialize_string<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_string(MapOnlyVisitor(visitor))
    }

    fn deserialize_bytes<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_bytes(MapOnlyVisitor(visitor))
    }

    fn deserialize_byte_buf<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_byte_buf(MapOnlyVisitor(visitor))
    }

    fn deserialize_option<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_option(MapOnlyVisitor(visitor))
    }

    fn deserialize_unit<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_unit(MapOnlyVisitor(visitor))
    }

    fn deserialize_unit_struct<V: Visitor<'de>>(
        self,
        name: &'static str,
        visitor: V,
    ) -> Result<V::Value, Self::Error> {
        self.0
            .deserialize_unit_struct(name, MapOnlyVisitor(visitor))
    }

    fn deserialize_newtype_struct<V: Visitor<'de>>(
        self,
        name: &'static str,
        visitor: V,
    ) -> Result<V::Value, Self::Error> {
        self.0
            .deserialize_newtype_struct(name, MapOnlyVisitor(visitor))
    }

    fn deserialize_seq<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_seq(MapOnlyVisitor(visitor))
    }

    fn deserialize_tuple<V: Visitor<'de>>(
        self,
        len: usize,
        visitor: V,
    ) -> Result<V::Value, Self::Error> {
        self.0.deserialize_tuple(len, MapOnlyVisitor(visitor))
    }

    fn deserialize_tuple_struct<V: Visitor<'de>>(
        self,
        name: &'static str,
        len: usize,
        visitor: V,
    ) -> Result<V::Value, Self::Error> {
        self.0
            .deserialize_tuple_struct(name, len, MapOnlyVisitor(visitor))
    }

    fn deserialize_map<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_map(MapOnlyVisitor(visitor))
    }

    fn deserialize_struct<V: Visitor<'de>>(
        self,
        _name: &'static str,
        _fields: &'static [&'static str],
        visitor: V,
    ) -> Result<V::Value, Self::Error> {
        self.0.deserialize_map(StructMapOnlyVisitor(visitor))
    }

    fn deserialize_enum<V: Visitor<'de>>(
        self,
        name: &'static str,
        variants: &'static [&'static str],
        visitor: V,
    ) -> Result<V::Value, Self::Error> {
        self.0
            .deserialize_enum(name, variants, MapOnlyVisitor(visitor))
    }

    fn deserialize_identifier<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_identifier(MapOnlyVisitor(visitor))
    }

    fn deserialize_ignored_any<V: Visitor<'de>>(self, visitor: V) -> Result<V::Value, Self::Error> {
        self.0.deserialize_ignored_any(MapOnlyVisitor(visitor))
    }
}

fn decode_request<T: DeserializeOwned>(bytes: &[u8]) -> Result<T, AbiError> {
    let normalized = validate_and_normalize_msgpack_frame(bytes)?;
    let mut de = rmp_serde::Deserializer::new(Cursor::new(normalized.as_slice()));
    let value = T::deserialize(MapOnlyDe(&mut de)).map_err(|err| {
        let msg = err.to_string();
        if msg.contains(ARRAY_STRUCT_ERR)
            || msg.contains("invalid type: sequence, expected struct")
        {
            AbiError::new(AlStatus::NotCanonical, msg)
        } else {
            AbiError::new(AlStatus::BadInput, msg)
        }
    })?;
    if de.get_ref().position() as usize != normalized.len() {
        return Err(AbiError::new(
            AlStatus::NotCanonical,
            "trailing bytes after MessagePack request",
        ));
    }
    Ok(value)
}

fn encode_response<T: Serialize>(value: &T) -> Result<Vec<u8>, AbiError> {
    rmp_serde::to_vec_named(value)
        .map_err(|err| AbiError::new(AlStatus::InternalInvariant, err.to_string()))
}

// ============================================================================
// Wire DTOs (strictly SubjectId-symmetric, deny_unknown_fields, tagged enums)
// ============================================================================

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct ImportKeyDto {
    schema: String,
    record: String,
}

impl ImportKeyDto {
    fn into_import_key(self) -> ImportKey {
        ImportKey::new(self.schema, self.record)
    }
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "snake_case")]
enum CustodySlotDto {
    Carrier,
    Pod,
    Airlock,
    Aboard,
}

impl CustodySlotDto {
    fn prefix(self) -> &'static str {
        match self {
            Self::Carrier => "carrier",
            Self::Pod => "pod",
            Self::Airlock => "airlock",
            Self::Aboard => "aboard",
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum PlaceKeyDto {
    None,
    Installation {
        installation_id: String,
    },
    Custody {
        subject_key: String,
        slot: CustodySlotDto,
    },
}

impl PlaceKeyDto {
    fn into_import_key(self) -> Result<Option<ImportKey>, AbiError> {
        match self {
            Self::None => Ok(None),
            Self::Installation { installation_id } => {
                Ok(Some(ImportKey::new("aetheria.installation", installation_id)))
            }
            Self::Custody { subject_key, slot } => {
                if subject_key.is_empty() || subject_key.len() > MAX_CUSTODY_SUBJECT_KEY_BYTES {
                    return Err(AbiError::new(
                        AlStatus::BadInput,
                        format!(
                            "custody subject_key length must be 1..={MAX_CUSTATION_LIMIT}",
                            MAX_CUSTATION_LIMIT = MAX_CUSTODY_SUBJECT_KEY_BYTES
                        ),
                    ));
                }
                Ok(Some(ImportKey::new(
                    "aetheria.custody",
                    format!("{}/{subject_key}", slot.prefix()),
                )))
            }
        }
    }
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "snake_case")]
enum ReputationAspectDto {
    Capability,
    Discretion,
}

impl ReputationAspectDto {
    fn tag(self) -> &'static str {
        match self {
            Self::Capability => "cap",
            Self::Discretion => "dis",
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum FactKeyDto {
    None,
    EconomyRecord {
        record_id: String,
    },
    Trigger {
        definition_id: String,
    },
    Reputation {
        subject: SubjectId,
        aspect: ReputationAspectDto,
        event_ref: String,
    },
}

impl FactKeyDto {
    fn into_import_key(self) -> Result<Option<ImportKey>, AbiError> {
        match self {
            Self::None => Ok(None),
            Self::EconomyRecord { record_id } => {
                Ok(Some(ImportKey::new("aetheria.record", record_id)))
            }
            Self::Trigger { definition_id } => {
                Ok(Some(ImportKey::new("aetheria.trigger", definition_id)))
            }
            Self::Reputation {
                subject,
                aspect,
                event_ref,
            } => {
                if event_ref.is_empty() || event_ref.len() > MAX_REPUTATION_EVENT_REF_BYTES {
                    return Err(AbiError::new(
                        AlStatus::BadInput,
                        format!(
                            "reputation event_ref length must be 1..={MAX_REPUTATION_EVENT_REF_BYTES}"
                        ),
                    ));
                }
                Ok(Some(ImportKey::new(
                    "aetheria.reputation",
                    format!("{}/{}/{event_ref}", subject.key_text(), aspect.tag()),
                )))
            }
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum AccessKindDto {
    Public,
    Restricted { requires: String },
}

impl From<AccessKindDto> for AccessKind {
    fn from(dto: AccessKindDto) -> Self {
        match dto {
            AccessKindDto::Public => AccessKind::Public,
            AccessKindDto::Restricted { requires } => AccessKind::Restricted {
                requires: AuthorityKindName(requires),
            },
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum ChannelReachDto {
    Subjects { members: BTreeSet<SubjectId> },
    Place { place: EntityId },
}

impl From<ChannelReachDto> for Reach {
    fn from(dto: ChannelReachDto) -> Self {
        match dto {
            ChannelReachDto::Subjects { members } => Reach::Subjects(members),
            ChannelReachDto::Place { place } => Reach::Place(place),
        }
    }
}

impl From<Reach> for ChannelReachDto {
    fn from(reach: Reach) -> Self {
        match reach {
            Reach::Subjects(members) => Self::Subjects { members },
            Reach::Place(place) => Self::Place { place },
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum AuthorityTargetDto {
    Subject { id: SubjectId },
    PlaceSubtree { id: EntityId },
}

impl From<AuthorityTargetDto> for AuthorityTargetRef {
    fn from(dto: AuthorityTargetDto) -> Self {
        match dto {
            AuthorityTargetDto::Subject { id } => AuthorityTargetRef::Subject(Ref::Existing(id)),
            AuthorityTargetDto::PlaceSubtree { id } => {
                AuthorityTargetRef::PlaceSubtree(Ref::Existing(id))
            }
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum DependencyTargetDto {
    Resource { id: EntityId },
    Route { id: EdgeId },
    Subject { id: SubjectId },
}

impl From<DependencyTargetDto> for DependencyRef {
    fn from(dto: DependencyTargetDto) -> Self {
        match dto {
            DependencyTargetDto::Resource { id } => DependencyRef::Resource(Ref::Existing(id)),
            DependencyTargetDto::Route { id } => DependencyRef::Route(Ref::Existing(id)),
            DependencyTargetDto::Subject { id } => DependencyRef::Subject(Ref::Existing(id)),
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum PressureSourceDto {
    Commitment {
        subject: SubjectId,
        key: CommitmentKey,
    },
    Dependency {
        target: DependencyTargetDto,
    },
    Subject {
        id: SubjectId,
    },
}

impl From<PressureSourceDto> for PressureSourceRef {
    fn from(dto: PressureSourceDto) -> Self {
        match dto {
            PressureSourceDto::Commitment { subject, key } => PressureSourceRef::Commitment {
                subject: Ref::Existing(subject),
                key,
            },
            PressureSourceDto::Dependency { target } => {
                PressureSourceRef::Dependency(target.into())
            }
            PressureSourceDto::Subject { id } => PressureSourceRef::Subject(Ref::Existing(id)),
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum AuthoredSourceDto {
    Witnessed,
    Evidenced,
}

impl From<AuthoredSourceDto> for AuthoredSource {
    fn from(dto: AuthoredSourceDto) -> Self {
        match dto {
            AuthoredSourceDto::Witnessed => AuthoredSource::Witnessed,
            AuthoredSourceDto::Evidenced => AuthoredSource::Evidenced,
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum AudienceDto {
    Colocated,
    Channel { id: EntityId },
}

impl From<AudienceDto> for AudienceRef {
    fn from(dto: AudienceDto) -> Self {
        match dto {
            AudienceDto::Colocated => AudienceRef::Colocated,
            AudienceDto::Channel { id } => AudienceRef::Channel(Ref::Existing(id)),
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum TargetDto {
    Subject { id: SubjectId },
    Entity { id: EntityId },
    Edge { id: EdgeId },
}

impl From<TargetDto> for Target {
    fn from(dto: TargetDto) -> Self {
        match dto {
            TargetDto::Subject { id } => Target::Subject(id),
            TargetDto::Entity { id } => Target::Entity(id),
            TargetDto::Edge { id } => Target::Edge(id),
        }
    }
}

impl From<Target> for TargetDto {
    fn from(target: Target) -> Self {
        match target {
            Target::Subject(id) => Self::Subject { id },
            Target::Entity(id) => Self::Entity { id },
            Target::Edge(id) => Self::Edge { id },
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct RoleBindingDto {
    role: String,
    target: TargetDto,
}

impl From<RoleBindingDto> for RoleBinding {
    fn from(dto: RoleBindingDto) -> Self {
        RoleBinding {
            role: Role(dto.role),
            target: dto.target.into(),
        }
    }
}

impl From<&RoleBinding> for RoleBindingDto {
    fn from(binding: &RoleBinding) -> Self {
        Self {
            role: binding.role.0.clone(),
            target: binding.target.into(),
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum MagnitudeDto {
    None,
    Quantity { value: u64 },
    Cost { value: u32 },
}

impl From<MagnitudeDto> for Magnitude {
    fn from(dto: MagnitudeDto) -> Self {
        match dto {
            MagnitudeDto::None => Magnitude::None,
            MagnitudeDto::Quantity { value } => Magnitude::Quantity(Quantity(value)),
            MagnitudeDto::Cost { value } => Magnitude::Cost(Cost(value)),
        }
    }
}

impl From<Magnitude> for MagnitudeDto {
    fn from(mag: Magnitude) -> Self {
        match mag {
            Magnitude::None => Self::None,
            Magnitude::Quantity(q) => Self::Quantity { value: q.0 },
            Magnitude::Cost(c) => Self::Cost { value: c.0 },
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct ProposedEffectDto {
    slot: usize,
    magnitude: MagnitudeDto,
}

impl From<ProposedEffectDto> for ProposedEffect {
    fn from(dto: ProposedEffectDto) -> Self {
        ProposedEffect {
            slot: dto.slot,
            magnitude: dto.magnitude.into(),
        }
    }
}

impl From<&ProposedEffect> for ProposedEffectDto {
    fn from(p: &ProposedEffect) -> Self {
        Self {
            slot: p.slot,
            magnitude: p.magnitude.into(),
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum BoundPreconditionDto {
    Present {
        at: EntityId,
    },
    Reachable {
        to: EntityId,
        within: u32,
    },
    Holds {
        resource: EntityId,
        at_least: u64,
    },
    Authorized {
        over: TargetDto,
        kind: String,
    },
    HasStanding {
        grievance: String,
    },
    Knows {
        fact: EntityId,
        at_least: Confidence,
    },
    CanBroadcast {
        via: AudienceViewDto,
    },
    CanReach {
        subject: SubjectId,
        via: AudienceViewDto,
    },
    Committed {
        to: SubjectId,
        kind: CommitmentKind,
    },
}

#[derive(Serialize, Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum AudienceViewDto {
    Colocated,
    Channel { id: EntityId },
}

impl From<AudienceViewDto> for Audience {
    fn from(dto: AudienceViewDto) -> Self {
        match dto {
            AudienceViewDto::Colocated => Audience::Colocated,
            AudienceViewDto::Channel { id } => Audience::Channel(id),
        }
    }
}

impl From<Audience> for AudienceViewDto {
    fn from(audience: Audience) -> Self {
        match audience {
            Audience::Colocated => Self::Colocated,
            Audience::Channel(id) => Self::Channel { id },
        }
    }
}

impl From<BoundPreconditionDto> for BoundPrecondition {
    fn from(dto: BoundPreconditionDto) -> Self {
        match dto {
            BoundPreconditionDto::Present { at } => BoundPrecondition::Present { at },
            BoundPreconditionDto::Reachable { to, within } => BoundPrecondition::Reachable {
                to,
                within: Cost(within),
            },
            BoundPreconditionDto::Holds { resource, at_least } => BoundPrecondition::Holds {
                resource,
                at_least: Quantity(at_least),
            },
            BoundPreconditionDto::Authorized { over, kind } => BoundPrecondition::Authorized {
                over: over.into(),
                kind: AuthorityKindName(kind),
            },
            BoundPreconditionDto::HasStanding { grievance } => BoundPrecondition::HasStanding {
                grievance: GrievanceKindName(grievance),
            },
            BoundPreconditionDto::Knows { fact, at_least } => {
                BoundPrecondition::Knows { fact, at_least }
            }
            BoundPreconditionDto::CanBroadcast { via } => {
                BoundPrecondition::CanBroadcast { via: via.into() }
            }
            BoundPreconditionDto::CanReach { subject, via } => BoundPrecondition::CanReach {
                subject,
                via: via.into(),
            },
            BoundPreconditionDto::Committed { to, kind } => {
                BoundPrecondition::Committed { to, kind }
            }
        }
    }
}

impl BoundPreconditionDto {
    fn into_precondition_ref(self) -> Result<PreconditionRef, AbiError> {
        Ok(match self {
            Self::Present { at } => PreconditionRef::Present {
                at: Ref::Existing(at),
            },
            Self::Reachable { to, within } => PreconditionRef::Reachable {
                to: Ref::Existing(to),
                within: Cost(within),
            },
            Self::Holds { resource, at_least } => PreconditionRef::Holds {
                resource: Ref::Existing(resource),
                at_least: Quantity(at_least),
            },
            Self::Authorized { over, kind } => PreconditionRef::Authorized {
                over: match over {
                    TargetDto::Subject { id } => AuthorityTargetRef::Subject(Ref::Existing(id)),
                    TargetDto::Entity { id } => AuthorityTargetRef::PlaceSubtree(Ref::Existing(id)),
                    TargetDto::Edge { .. } => {
                        return Err(AbiError::new(
                            AlStatus::BadInput,
                            "authority target in commitment precondition cannot be an edge",
                        ));
                    }
                },
                kind: AuthorityKindName(kind),
            },
            Self::HasStanding { grievance } => PreconditionRef::HasStanding {
                grievance: GrievanceKindName(grievance),
            },
            Self::Knows { fact, at_least } => PreconditionRef::Knows {
                fact: Ref::Existing(fact),
                at_least,
            },
            Self::CanBroadcast { via } => PreconditionRef::CanBroadcast {
                via: match via {
                    AudienceViewDto::Colocated => AudienceRef::Colocated,
                    AudienceViewDto::Channel { id } => AudienceRef::Channel(Ref::Existing(id)),
                },
            },
            Self::CanReach { subject, via } => PreconditionRef::CanReach {
                subject: Ref::Existing(subject),
                via: match via {
                    AudienceViewDto::Colocated => AudienceRef::Colocated,
                    AudienceViewDto::Channel { id } => AudienceRef::Channel(Ref::Existing(id)),
                },
            },
            Self::Committed { to, kind } => PreconditionRef::Committed {
                to: Ref::Existing(to),
                kind,
            },
        })
    }
}

// ---- Genesis DTOs ----

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct GrammarRoleDto {
    role: String,
    referent: crate::GrammarReferentKind,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct GrammarVerbDto {
    render_path: RenderPath,
    #[serde(default)]
    roles: Vec<GrammarRoleDto>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct GrammarBindingDto {
    schema_id: String,
    revision: u32,
    digest: String,
    verbs: BTreeMap<String, GrammarVerbDto>,
}

impl GrammarBindingDto {
    fn into_binding(self) -> Result<GrammarBinding, AbiError> {
        let verbs = self.verbs.into_iter().map(|(k, v)| {
            (
                k,
                GrammarVerb {
                    render_path: v.render_path,
                    roles: v
                        .roles
                        .into_iter()
                        .map(|r| crate::GrammarRole {
                            role: r.role,
                            referent: r.referent,
                        })
                        .collect(),
                },
            )
        });
        let bound = GrammarBinding::new(self.schema_id, self.revision, verbs)
            .map_err(|err| AbiError::new(AlStatus::BadInput, err.to_string()))?;
        if bound.identity().digest != self.digest {
            return Err(AbiError::new(
                AlStatus::BadInput,
                "grammar digest does not match its verbs",
            ));
        }
        Ok(bound)
    }
}

#[derive(PartialEq, Eq, PartialOrd, Ord, Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum RefDto<Id> {
    Draft { handle: String },
    Existing { id: Id },
}

impl<Id> From<RefDto<Id>> for Ref<Id> {
    fn from(dto: RefDto<Id>) -> Self {
        match dto {
            RefDto::Draft { handle } => Ref::Draft(DraftHandle::new(handle)),
            RefDto::Existing { id } => Ref::Existing(id),
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum GenesisReachDto {
    Subjects { members: BTreeSet<RefDto<SubjectId>> },
    Place { place: RefDto<EntityId> },
}

impl From<GenesisReachDto> for ReachRef {
    fn from(dto: GenesisReachDto) -> Self {
        match dto {
            GenesisReachDto::Subjects { members } => {
                // Note: Ref doesn't impl Ord directly unless we wrap; wait - ReachRef uses BTreeSet<Ref<SubjectId>>!
                ReachRef::Subjects(members.into_iter().map(Ref::from).collect())
            }
            GenesisReachDto::Place { place } => ReachRef::Place(place.into()),
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum GenesisAuthorityTargetDto {
    Subject { subject: RefDto<SubjectId> },
    PlaceSubtree { place: RefDto<EntityId> },
}

impl From<GenesisAuthorityTargetDto> for AuthorityTargetRef {
    fn from(dto: GenesisAuthorityTargetDto) -> Self {
        match dto {
            GenesisAuthorityTargetDto::Subject { subject } => {
                AuthorityTargetRef::Subject(subject.into())
            }
            GenesisAuthorityTargetDto::PlaceSubtree { place } => {
                AuthorityTargetRef::PlaceSubtree(place.into())
            }
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum GenesisDependencyTargetDto {
    Resource { resource: RefDto<EntityId> },
    Route { route: RefDto<EdgeId> },
    Subject { subject: RefDto<SubjectId> },
}

impl From<GenesisDependencyTargetDto> for DependencyRef {
    fn from(dto: GenesisDependencyTargetDto) -> Self {
        match dto {
            GenesisDependencyTargetDto::Resource { resource } => {
                DependencyRef::Resource(resource.into())
            }
            GenesisDependencyTargetDto::Route { route } => DependencyRef::Route(route.into()),
            GenesisDependencyTargetDto::Subject { subject } => {
                DependencyRef::Subject(subject.into())
            }
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum GenesisAudienceDto {
    Colocated,
    Channel { channel: RefDto<EntityId> },
}

impl From<GenesisAudienceDto> for AudienceRef {
    fn from(dto: GenesisAudienceDto) -> Self {
        match dto {
            GenesisAudienceDto::Colocated => AudienceRef::Colocated,
            GenesisAudienceDto::Channel { channel } => AudienceRef::Channel(channel.into()),
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum GenesisPreconditionRefDto {
    Present {
        at: RefDto<EntityId>,
    },
    Reachable {
        to: RefDto<EntityId>,
        within: u32,
    },
    Holds {
        resource: RefDto<EntityId>,
        at_least: u64,
    },
    Authorized {
        over: GenesisAuthorityTargetDto,
        kind: String,
    },
    HasStanding {
        grievance: String,
    },
    Knows {
        fact: RefDto<EntityId>,
        at_least: Confidence,
    },
    CanBroadcast {
        via: GenesisAudienceDto,
    },
    CanReach {
        subject: RefDto<SubjectId>,
        via: GenesisAudienceDto,
    },
    Committed {
        to: RefDto<SubjectId>,
        kind: CommitmentKind,
    },
}

impl From<GenesisPreconditionRefDto> for PreconditionRef {
    fn from(dto: GenesisPreconditionRefDto) -> Self {
        match dto {
            GenesisPreconditionRefDto::Present { at } => PreconditionRef::Present { at: at.into() },
            GenesisPreconditionRefDto::Reachable { to, within } => PreconditionRef::Reachable {
                to: to.into(),
                within: Cost(within),
            },
            GenesisPreconditionRefDto::Holds { resource, at_least } => PreconditionRef::Holds {
                resource: resource.into(),
                at_least: Quantity(at_least),
            },
            GenesisPreconditionRefDto::Authorized { over, kind } => PreconditionRef::Authorized {
                over: over.into(),
                kind: AuthorityKindName(kind),
            },
            GenesisPreconditionRefDto::HasStanding { grievance } => PreconditionRef::HasStanding {
                grievance: GrievanceKindName(grievance),
            },
            GenesisPreconditionRefDto::Knows { fact, at_least } => PreconditionRef::Knows {
                fact: fact.into(),
                at_least,
            },
            GenesisPreconditionRefDto::CanBroadcast { via } => {
                PreconditionRef::CanBroadcast { via: via.into() }
            }
            GenesisPreconditionRefDto::CanReach { subject, via } => PreconditionRef::CanReach {
                subject: subject.into(),
                via: via.into(),
            },
            GenesisPreconditionRefDto::Committed { to, kind } => PreconditionRef::Committed {
                to: to.into(),
                kind,
            },
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum RefKindDto {
    Subject { kind: Option<SubjectKind> },
    Entity { kind: EntityKind },
    Edge { kind: patch::EdgeKind },
    Affordance,
}

impl From<RefKindDto> for RefKind {
    fn from(dto: RefKindDto) -> Self {
        match dto {
            RefKindDto::Subject { kind } => RefKind::Subject(kind),
            RefKindDto::Entity { kind } => RefKind::Entity(kind),
            RefKindDto::Edge { kind } => RefKind::Edge(kind),
            RefKindDto::Affordance => RefKind::Affordance,
        }
    }
}

impl From<RefKind> for RefKindDto {
    fn from(kind: RefKind) -> Self {
        match kind {
            RefKind::Subject(kind) => Self::Subject { kind },
            RefKind::Entity(kind) => Self::Entity { kind },
            RefKind::Edge(kind) => Self::Edge { kind },
            RefKind::Affordance => Self::Affordance,
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct RoleSpecDto {
    role: String,
    kind: RefKindDto,
}

impl From<RoleSpecDto> for RoleSpec {
    fn from(dto: RoleSpecDto) -> Self {
        RoleSpec {
            role: Role(dto.role),
            kind: dto.kind.into(),
        }
    }
}

impl From<&RoleSpec> for RoleSpecDto {
    fn from(spec: &RoleSpec) -> Self {
        Self {
            role: spec.role.0.clone(),
            kind: spec.kind.into(),
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum AudienceSpecDto {
    Colocated,
    Channel { role: String },
}

impl From<AudienceSpecDto> for AudienceSpec {
    fn from(dto: AudienceSpecDto) -> Self {
        match dto {
            AudienceSpecDto::Colocated => AudienceSpec::Colocated,
            AudienceSpecDto::Channel { role } => AudienceSpec::Channel(Role(role)),
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum PreconditionDto {
    Present { at: String },
    Reachable { to: String, within: u32 },
    Holds { resource: String, at_least: u64 },
    Authorized { over: String, kind: String },
    HasStanding { grievance: String },
    Knows { fact: String, at_least: Confidence },
    CanBroadcast { via: AudienceSpecDto },
    CanReach { subject: String, via: AudienceSpecDto },
    Committed { to: String, kind: CommitmentKind },
}

impl From<PreconditionDto> for Precondition {
    fn from(dto: PreconditionDto) -> Self {
        match dto {
            PreconditionDto::Present { at } => Precondition::Present { at: Role(at) },
            PreconditionDto::Reachable { to, within } => Precondition::Reachable {
                to: Role(to),
                within: Cost(within),
            },
            PreconditionDto::Holds { resource, at_least } => Precondition::Holds {
                resource: Role(resource),
                at_least: Quantity(at_least),
            },
            PreconditionDto::Authorized { over, kind } => Precondition::Authorized {
                over: Role(over),
                kind: AuthorityKindName(kind),
            },
            PreconditionDto::HasStanding { grievance } => Precondition::HasStanding {
                grievance: GrievanceKindName(grievance),
            },
            PreconditionDto::Knows { fact, at_least } => Precondition::Knows {
                fact: Role(fact),
                at_least,
            },
            PreconditionDto::CanBroadcast { via } => {
                Precondition::CanBroadcast { via: via.into() }
            }
            PreconditionDto::CanReach { subject, via } => Precondition::CanReach {
                subject: Role(subject),
                via: via.into(),
            },
            PreconditionDto::Committed { to, kind } => Precondition::Committed {
                to: Role(to),
                kind,
            },
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum ComponentOpKindDto {
    Relocate,
    OpenRoute,
    CloseRoute,
    AlterCost,
    Transfer,
    Transform,
    Consume,
    Bind,
    Release,
    GrantAuthority { kind: String },
    RevokeAuthority { kind: String },
    InstallIncumbent { office: String },
    VacateOffice { office: String },
    AcquireKnowledge { confidence: Confidence },
    Witness { confidence: Confidence },
    Forget,
    CreateCommitment {
        kind: CommitmentKind,
        horizon: u32,
        #[serde(default)]
        period: Option<u32>,
    },
    AdvancePressure { by: u32 },
    ReducePressure { by: u32 },
    ResolvePressure,
}

impl TryFrom<ComponentOpKindDto> for ComponentOpKind {
    type Error = AbiError;

    fn try_from(dto: ComponentOpKindDto) -> Result<Self, Self::Error> {
        Ok(match dto {
            ComponentOpKindDto::Relocate => Self::Relocate,
            ComponentOpKindDto::OpenRoute => Self::OpenRoute,
            ComponentOpKindDto::CloseRoute => Self::CloseRoute,
            ComponentOpKindDto::AlterCost => Self::AlterCost,
            ComponentOpKindDto::Transfer => Self::Transfer,
            ComponentOpKindDto::Transform => Self::Transform,
            ComponentOpKindDto::Consume => Self::Consume,
            ComponentOpKindDto::Bind => Self::Bind,
            ComponentOpKindDto::Release => Self::Release,
            ComponentOpKindDto::GrantAuthority { kind } => Self::GrantAuthority {
                kind: AuthorityKindName(kind),
            },
            ComponentOpKindDto::RevokeAuthority { kind } => Self::RevokeAuthority {
                kind: AuthorityKindName(kind),
            },
            ComponentOpKindDto::InstallIncumbent { office } => Self::InstallIncumbent {
                office: OfficeName(office),
            },
            ComponentOpKindDto::VacateOffice { office } => Self::VacateOffice {
                office: OfficeName(office),
            },
            ComponentOpKindDto::AcquireKnowledge { confidence } => {
                Self::AcquireKnowledge { confidence }
            }
            ComponentOpKindDto::Witness { confidence } => Self::Witness { confidence },
            ComponentOpKindDto::Forget => Self::Forget,
            ComponentOpKindDto::CreateCommitment {
                kind,
                horizon,
                period,
            } => {
                let horizon = TickMinutes::new(horizon).ok_or_else(|| {
                    AbiError::new(AlStatus::BadInput, "commitment horizon must be 1..=525600")
                })?;
                let period = match period {
                    Some(p) => Some(TickMinutes::new(p).ok_or_else(|| {
                        AbiError::new(AlStatus::BadInput, "commitment period must be 1..=525600")
                    })?),
                    None => None,
                };
                Self::CreateCommitment {
                    kind,
                    horizon,
                    period,
                }
            }
            ComponentOpKindDto::AdvancePressure { by } => Self::AdvancePressure {
                by: PressureMagnitude(by),
            },
            ComponentOpKindDto::ReducePressure { by } => Self::ReducePressure {
                by: PressureMagnitude(by),
            },
            ComponentOpKindDto::ResolvePressure => Self::ResolvePressure,
        })
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum BoundsDto {
    None,
    Quantity { max: u64 },
    Cost { max: u32 },
}

impl From<BoundsDto> for Bounds {
    fn from(dto: BoundsDto) -> Self {
        match dto {
            BoundsDto::None => Bounds::None,
            BoundsDto::Quantity { max } => Bounds::Quantity(Quantity(max)),
            BoundsDto::Cost { max } => Bounds::Cost(Cost(max)),
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct EffectSlotDto {
    op_kind: ComponentOpKindDto,
    #[serde(default)]
    roles: Vec<String>,
    bounds: BoundsDto,
}

impl TryFrom<EffectSlotDto> for EffectSlot {
    type Error = AbiError;

    fn try_from(dto: EffectSlotDto) -> Result<Self, Self::Error> {
        Ok(EffectSlot {
            op_kind: dto.op_kind.try_into()?,
            roles: dto.roles.into_iter().map(Role).collect(),
            bounds: dto.bounds.into(),
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct OutcomeBandDto {
    weight: u32,
    #[serde(default)]
    effects: Vec<usize>,
}

impl From<OutcomeBandDto> for OutcomeBand {
    fn from(dto: OutcomeBandDto) -> Self {
        OutcomeBand {
            weight: dto.weight,
            effects: dto.effects,
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum GenesisFactStandingDto {
    Canonical { evidence: String },
    Claimed { by: RefDto<SubjectId> },
    Ruled,
}

impl From<GenesisFactStandingDto> for FactStandingRef {
    fn from(dto: GenesisFactStandingDto) -> Self {
        match dto {
            GenesisFactStandingDto::Canonical { evidence } => FactStandingRef::Canonical {
                evidence: EvidenceRef::new(evidence),
            },
            GenesisFactStandingDto::Claimed { by } => FactStandingRef::Claimed { by: by.into() },
            GenesisFactStandingDto::Ruled => FactStandingRef::Ruled,
        }
    }
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum GenesisDeclarationDto {
    Place {
        handle: String,
        label: String,
        #[serde(default)]
        container: Option<RefDto<EntityId>>,
        #[serde(default = "default_place_key")]
        key: PlaceKeyDto,
    },
    Resource {
        handle: String,
        label: String,
    },
    Route {
        handle: String,
        label: String,
        from: RefDto<EntityId>,
        to: RefDto<EntityId>,
        access: AccessKindDto,
        cost: u32,
    },
    Channel {
        handle: String,
        label: String,
        reach: GenesisReachDto,
        #[serde(default)]
        controller: Option<RefDto<SubjectId>>,
    },
    Affordance {
        handle: String,
        kind: String,
        #[serde(default)]
        roles: Vec<RoleSpecDto>,
        #[serde(default)]
        preconditions: Vec<PreconditionDto>,
        #[serde(default)]
        effect_slots: Vec<EffectSlotDto>,
        outcome_bands: Vec<OutcomeBandDto>,
        #[serde(default)]
        carries_speech: bool,
        #[serde(default)]
        carries_order: bool,
    },
    Subject {
        handle: String,
        label: String,
        kind: SubjectKind,
        #[serde(default)]
        affordances: Vec<RefDto<AffordanceId>>,
        #[serde(default)]
        position: Option<RefDto<EntityId>>,
        #[serde(default)]
        import_key: Option<ImportKeyDto>,
    },
    Fact {
        handle: String,
        label: String,
        statement: Statement,
        standing: GenesisFactStandingDto,
        #[serde(default = "default_fact_key")]
        key: FactKeyDto,
    },
}

fn default_place_key() -> PlaceKeyDto {
    PlaceKeyDto::None
}

fn default_fact_key() -> FactKeyDto {
    FactKeyDto::None
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum GenesisOpDto {
    Admit {
        holder: RefDto<SubjectId>,
        resource: RefDto<EntityId>,
        qty: u64,
        evidence: String,
    },
    Mint {
        holder: RefDto<SubjectId>,
        resource: RefDto<EntityId>,
        qty: u64,
    },
    CloseRoute {
        route: RefDto<EdgeId>,
    },
    Bind {
        subject: RefDto<SubjectId>,
        target: GenesisDependencyTargetDto,
    },
    GrantAuthority {
        holder: RefDto<SubjectId>,
        kind: String,
        over: GenesisAuthorityTargetDto,
    },
    OpenOffice {
        institution: RefDto<SubjectId>,
        office: String,
        delegated: BTreeSet<String>,
    },
    InstallIncumbent {
        institution: RefDto<SubjectId>,
        office: String,
        incumbent: RefDto<SubjectId>,
    },
    OpenForum {
        grievance: String,
        forum: RefDto<SubjectId>,
        standing: GenesisAuthorityTargetDto,
    },
    AcquireKnowledge {
        subject: RefDto<SubjectId>,
        fact: RefDto<EntityId>,
        source: AuthoredSourceDto,
        confidence: Confidence,
    },
    Witness {
        fact: RefDto<EntityId>,
        place: RefDto<EntityId>,
        confidence: Confidence,
    },
    CreateCommitment {
        subject: RefDto<SubjectId>,
        #[serde(default)]
        counterparty: Option<RefDto<SubjectId>>,
        kind: CommitmentKind,
        due: u64,
        #[serde(default)]
        period: Option<u32>,
        #[serde(default)]
        checks: Vec<GenesisPreconditionRefDto>,
        statement: Statement,
    },
}

impl TryFrom<GenesisOpDto> for ComponentOp {
    type Error = AbiError;

    fn try_from(dto: GenesisOpDto) -> Result<Self, Self::Error> {
        Ok(match dto {
            GenesisOpDto::Admit {
                holder,
                resource,
                qty,
                evidence,
            } => ComponentOp::Admit {
                holder: holder.into(),
                resource: resource.into(),
                qty: Quantity(qty),
                evidence: EvidenceRef::new(evidence),
            },
            GenesisOpDto::Mint {
                holder,
                resource,
                qty,
            } => ComponentOp::Mint {
                holder: holder.into(),
                resource: resource.into(),
                qty: Quantity(qty),
            },
            GenesisOpDto::CloseRoute { route } => ComponentOp::CloseRoute {
                route: route.into(),
            },
            GenesisOpDto::Bind { subject, target } => ComponentOp::Bind {
                subject: subject.into(),
                target: target.into(),
            },
            GenesisOpDto::GrantAuthority { holder, kind, over } => ComponentOp::GrantAuthority {
                holder: holder.into(),
                grant: AuthorityGrantRef {
                    kind: AuthorityKindName(kind),
                    over: over.into(),
                },
            },
            GenesisOpDto::OpenOffice {
                institution,
                office,
                delegated,
            } => ComponentOp::OpenOffice {
                institution: institution.into(),
                office: OfficeName(office),
                delegated: delegated.into_iter().map(AuthorityKindName).collect(),
            },
            GenesisOpDto::InstallIncumbent {
                institution,
                office,
                incumbent,
            } => ComponentOp::InstallIncumbent {
                institution: institution.into(),
                office: OfficeName(office),
                incumbent: incumbent.into(),
            },
            GenesisOpDto::OpenForum {
                grievance,
                forum,
                standing,
            } => ComponentOp::OpenForum {
                grievance: GrievanceKindName(grievance),
                forum: forum.into(),
                standing: standing.into(),
            },
            GenesisOpDto::AcquireKnowledge {
                subject,
                fact,
                source,
                confidence,
            } => ComponentOp::AcquireKnowledge {
                subject: subject.into(),
                fact: fact.into(),
                source: source.into(),
                confidence,
            },
            GenesisOpDto::Witness {
                fact,
                place,
                confidence,
            } => ComponentOp::Witness {
                fact: fact.into(),
                place: place.into(),
                confidence,
            },
            GenesisOpDto::CreateCommitment {
                subject,
                counterparty,
                kind,
                due,
                period,
                checks,
                statement,
            } => {
                let period = match period {
                    Some(p) => Some(TickMinutes::new(p).ok_or_else(|| {
                        AbiError::new(AlStatus::BadInput, "commitment period must be 1..=525600")
                    })?),
                    None => None,
                };
                ComponentOp::CreateCommitment {
                    subject: subject.into(),
                    counterparty: counterparty.map(Ref::from),
                    kind,
                    due: FictionalMinutes(due),
                    period,
                    checks: checks.into_iter().map(PreconditionRef::from).collect(),
                    statement,
                }
            }
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct GenesisRequest {
    owner: String,
    title: String,
    #[serde(default)]
    grammar: Option<GrammarBindingDto>,
    #[serde(default)]
    declarations: Vec<GenesisDeclarationDto>,
    #[serde(default)]
    operations: Vec<GenesisOpDto>,
    #[serde(default)]
    evidence: Vec<String>,
}

// ---- OpenMeta ----

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct ExpectedHeadDto {
    revision: u64,
    state_digest: String,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct OpenMeta {
    #[serde(default)]
    expected_head: Option<ExpectedHeadDto>,
}

// ---- SubmitRequest & NarrativeCommand ----

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct SubmitRequest {
    expected_revision: u64,
    command: NarrativeCommand,
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum FactBatchStandingDto {
    Canonical { evidence: String },
    Claimed { by: SubjectId },
    Ruled,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct FactBatchItemDto {
    #[serde(default)]
    handle: Option<String>,
    label: String,
    #[serde(default = "default_fact_key")]
    key: FactKeyDto,
    statement: Statement,
    standing: FactBatchStandingDto,
    #[serde(default)]
    evidence: Vec<String>,
    #[serde(default)]
    witness_at: Option<EntityId>,
    #[serde(default)]
    deliver_to: Vec<SubjectId>,
    confidence: Confidence,
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum NarrativeCommand {
    AdvanceTime {
        minutes: u32,
    },
    RegisterSubject {
        handle: String,
        label: String,
        kind: SubjectKind,
        #[serde(default)]
        affordances: Vec<AffordanceId>,
        #[serde(default)]
        position: Option<EntityId>,
        #[serde(default)]
        import_key: Option<ImportKeyDto>,
    },
    RegisterPlace {
        handle: String,
        label: String,
        #[serde(default)]
        container: Option<EntityId>,
        key: PlaceKeyDto,
    },
    DeclareRoute {
        handle: String,
        label: String,
        from: EntityId,
        to: EntityId,
        access: AccessKindDto,
        cost: u32,
    },
    SetRouteOpen {
        route: EdgeId,
        open: bool,
    },
    RelocateSubject {
        subject: SubjectId,
        route: EdgeId,
    },
    OpenRouteAndRelocate {
        subject: SubjectId,
        route: EdgeId,
    },
    DeclareChannel {
        handle: String,
        label: String,
        reach: ChannelReachDto,
        #[serde(default)]
        controller: Option<SubjectId>,
    },
    SetChannelReach {
        channel: EntityId,
        reach: ChannelReachDto,
    },
    GrantAffordance {
        subject: SubjectId,
        affordance: AffordanceId,
    },
    RevokeAffordance {
        subject: SubjectId,
        affordance: AffordanceId,
    },
    RetireSubject {
        subject: SubjectId,
    },
    DeclareFactsBatch {
        records: Vec<FactBatchItemDto>,
    },
    AcquireKnowledge {
        subject: SubjectId,
        fact: EntityId,
        source: AuthoredSourceDto,
        confidence: Confidence,
    },
    CommunicateFact {
        speaker: SubjectId,
        fact: EntityId,
        to: AudienceDto,
    },
    WitnessFactAtPlace {
        fact: EntityId,
        place: EntityId,
        confidence: Confidence,
    },
    ForgetKnowledge {
        subject: SubjectId,
        fact: EntityId,
    },
    ForgetKnowledgeBatch {
        subject: SubjectId,
        facts: Vec<EntityId>,
    },
    GrantAuthority {
        holder: SubjectId,
        kind: String,
        over: AuthorityTargetDto,
    },
    RevokeAuthority {
        holder: SubjectId,
        kind: String,
        over: AuthorityTargetDto,
    },
    OpenOffice {
        institution: SubjectId,
        office: String,
        delegated: BTreeSet<String>,
    },
    CloseOffice {
        institution: SubjectId,
        office: String,
    },
    InstallIncumbent {
        institution: SubjectId,
        office: String,
        incumbent: SubjectId,
    },
    VacateOffice {
        institution: SubjectId,
        office: String,
    },
    OpenForum {
        grievance: String,
        forum: SubjectId,
        standing: AuthorityTargetDto,
    },
    CloseForum {
        grievance: String,
    },
    CreateCommitment {
        subject: SubjectId,
        #[serde(default)]
        counterparty: Option<SubjectId>,
        kind: CommitmentKind,
        due: u64,
        #[serde(default)]
        period: Option<u32>,
        #[serde(default)]
        checks: Vec<BoundPreconditionDto>,
        statement: Statement,
    },
    DischargeCommitment {
        subject: SubjectId,
        key: CommitmentKey,
    },
    BindDependency {
        subject: SubjectId,
        target: DependencyTargetDto,
    },
    ReleaseDependency {
        subject: SubjectId,
        target: DependencyTargetDto,
    },
    AdvancePressure {
        source: PressureSourceDto,
        target: SubjectId,
        by: u32,
    },
    ReducePressure {
        source: PressureSourceDto,
        target: SubjectId,
        by: u32,
    },
    ResolvePressure {
        source: PressureSourceDto,
        target: SubjectId,
    },
    Act {
        actor: SubjectId,
        affordance: AffordanceId,
        #[serde(default)]
        bindings: Vec<RoleBindingDto>,
        #[serde(default)]
        proposed: Vec<ProposedEffectDto>,
        #[serde(default)]
        speech: Option<Statement>,
        #[serde(default)]
        display: Option<Statement>,
        #[serde(default, with = "opt_bin_bytes")]
        order_payload: Option<Vec<u8>>,
    },
}

// ---- QueryRequest (Observer vs System) ----

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum QueryRequest {
    Observer(ObserverQuery),
    System(SystemQuery),
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum ObserverQuery {
    Head,
    Knowledge { actor: SubjectId },
}

#[derive(Deserialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case", deny_unknown_fields)]
enum SystemQuery {
    PullDeltas {
        from_revision: u64,
        max_commits: u32,
    },
    PullArchivedOrders {
        from_index: u64,
        max_items: u32,
    },
    SubjectsAtPlace {
        place: EntityId,
    },
    LookupImportKey {
        key: ImportKeyDto,
    },
    CheckGate {
        actor: SubjectId,
        checks: Vec<BoundPreconditionDto>,
    },
    CheckAffordance {
        actor: SubjectId,
        affordance: AffordanceId,
        #[serde(default)]
        bindings: Vec<RoleBindingDto>,
    },
}

// ---- Response DTOs ----

#[derive(Serialize)]
struct CreationReceiptDto {
    command_id: CommandId,
    world_id: WorldId,
    resulting_state_digest: String,
    commit_digest: String,
}

#[derive(Serialize)]
struct SubmitReceiptDto {
    command_id: CommandId,
    resulting_revision: u64,
    resulting_state_digest: String,
    commit_digest: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    event_id: Option<EventId>,
    #[serde(skip_serializing_if = "Option::is_none")]
    order_payload_digest: Option<String>,
}

#[derive(Serialize)]
struct HeadDto {
    world_id: WorldId,
    revision: u64,
    now: FictionalMinutes,
    state_digest: String,
    last_commit_digest: Option<String>,
    time_advance_count: u64,
}

#[derive(Serialize)]
struct ObserverAffordanceDto {
    id: AffordanceId,
    kind: AffordanceKindName,
    roles: Vec<RoleSpecDto>,
    carries_speech: bool,
    carries_order: bool,
    render_path: Option<RenderPath>,
}

#[derive(Serialize)]
struct RouteDto {
    id: EdgeId,
    label: String,
    from: EntityId,
    to: EntityId,
    access: AccessKindViewDto,
    cost: Cost,
    open: bool,
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum AccessKindViewDto {
    Public,
    Restricted { requires: AuthorityKindName },
}

impl From<&AccessKind> for AccessKindViewDto {
    fn from(access: &AccessKind) -> Self {
        match access {
            AccessKind::Public => Self::Public,
            AccessKind::Restricted { requires } => Self::Restricted {
                requires: requires.clone(),
            },
        }
    }
}

#[derive(Serialize)]
struct ChannelDto {
    id: EntityId,
    reach: ChannelReachDto,
    controller: Option<SubjectId>,
}

#[derive(Serialize)]
struct HoldingDto {
    resource: EntityId,
    quantity: Quantity,
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum DependencyTargetViewDto {
    Resource { id: EntityId },
    Route { id: EdgeId },
    Subject { id: SubjectId },
}

impl From<DependencyTarget> for DependencyTargetViewDto {
    fn from(target: DependencyTarget) -> Self {
        match target {
            DependencyTarget::Resource(id) => Self::Resource { id },
            DependencyTarget::Route(id) => Self::Route { id },
            DependencyTarget::Subject(id) => Self::Subject { id },
        }
    }
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum AuthorityTargetViewDto {
    Subject { id: SubjectId },
    PlaceSubtree { id: EntityId },
}

impl From<AuthorityTarget> for AuthorityTargetViewDto {
    fn from(target: AuthorityTarget) -> Self {
        match target {
            AuthorityTarget::Subject(id) => Self::Subject { id },
            AuthorityTarget::PlaceSubtree(id) => Self::PlaceSubtree { id },
        }
    }
}

#[derive(Serialize)]
struct AuthorityGrantViewDto {
    kind: AuthorityKindName,
    over: AuthorityTargetViewDto,
}

impl From<&AuthorityGrant> for AuthorityGrantViewDto {
    fn from(grant: &AuthorityGrant) -> Self {
        Self {
            kind: grant.kind.clone(),
            over: grant.over.into(),
        }
    }
}

#[derive(Serialize)]
struct OfficeDto {
    institution: SubjectId,
    office: OfficeName,
    incumbent: Option<SubjectId>,
    authority: Vec<AuthorityGrantViewDto>,
}

#[derive(Serialize)]
struct ForumDto {
    grievance: GrievanceKindName,
    forum: SubjectId,
}

#[derive(Serialize)]
struct CommitmentDto {
    key: CommitmentKey,
    kind: CommitmentKind,
    counterparty: Option<SubjectId>,
    due: FictionalMinutes,
    period: Option<TickMinutes>,
    statement: Statement,
    past_due: bool,
}

#[derive(Serialize)]
struct FavorDto {
    promisor: SubjectId,
    key: CommitmentKey,
    kind: CommitmentKind,
    due: FictionalMinutes,
    period: Option<TickMinutes>,
    statement: Statement,
    past_due: bool,
}

impl From<FavorSnapshot> for FavorDto {
    fn from(f: FavorSnapshot) -> Self {
        Self {
            promisor: f.promisor,
            key: f.key,
            kind: f.kind,
            due: f.due,
            period: f.period,
            statement: f.statement,
            past_due: f.past_due,
        }
    }
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum PressureSourceViewDto {
    Commitment {
        subject: SubjectId,
        key: CommitmentKey,
    },
    Dependency {
        target: DependencyTargetViewDto,
    },
    Subject {
        id: SubjectId,
    },
}

impl From<PressureSource> for PressureSourceViewDto {
    fn from(source: PressureSource) -> Self {
        match source {
            PressureSource::Commitment { subject, key } => Self::Commitment { subject, key },
            PressureSource::Dependency(target) => Self::Dependency {
                target: target.into(),
            },
            PressureSource::Subject(id) => Self::Subject { id },
        }
    }
}

#[derive(Serialize)]
struct PressureDto {
    source: PressureSourceViewDto,
    magnitude: PressureMagnitude,
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum FactStandingViewDto {
    Canonical,
    Claimed { by: SubjectId },
    Ruled,
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum KnowledgeSourceViewDto {
    Witnessed,
    Told {
        by: SubjectId,
        via: Option<EntityId>,
    },
    Seen {
        by: SubjectId,
    },
    Evidenced,
}

impl From<KnowledgeSource> for KnowledgeSourceViewDto {
    fn from(source: KnowledgeSource) -> Self {
        match source {
            KnowledgeSource::Witnessed => Self::Witnessed,
            KnowledgeSource::Told { by, via } => Self::Told { by, via },
            KnowledgeSource::Seen { by } => Self::Seen { by },
            KnowledgeSource::Evidenced => Self::Evidenced,
        }
    }
}

#[derive(Serialize)]
struct KnowledgeDto {
    fact: EntityId,
    import_key: Option<ImportKey>,
    statement: Statement,
    standing: FactStandingViewDto,
    confidence: Confidence,
    source: KnowledgeSourceViewDto,
    minted_at: Option<u64>,
    acquired_at: u64,
}

#[derive(Serialize)]
struct ObserverSnapshotDto {
    world_id: WorldId,
    revision: u64,
    now: FictionalMinutes,
    state_digest: String,
    subject_id: SubjectId,
    label: String,
    kind: SubjectKind,
    import_key: Option<ImportKey>,
    retired: bool,
    position: Option<EntityId>,
    last_acted_at: Option<u64>,
    affordances: Vec<ObserverAffordanceDto>,
    routes: Vec<RouteDto>,
    controls: Vec<ChannelDto>,
    holdings: Vec<HoldingDto>,
    dependencies: Vec<DependencyTargetViewDto>,
    authority: Vec<AuthorityGrantViewDto>,
    offices_held: Vec<OfficeDto>,
    offices_granted: Vec<OfficeDto>,
    redress: Vec<ForumDto>,
    commitments_owed_by_self: Vec<CommitmentDto>,
    favors_owed_to_self: Vec<FavorDto>,
    pressures: Vec<PressureDto>,
    knowledge: Vec<KnowledgeDto>,
}

// ---- SystemQuery Response DTOs ----

#[derive(Serialize)]
struct DeltaBatchDto {
    commits: Vec<CommitDeltaDto>,
    next_revision: u64,
    has_more: bool,
}

#[derive(Serialize)]
struct ArchivedDischargedCommitmentDto {
    subject: SubjectId,
    key: CommitmentKey,
    statement: Statement,
}

#[derive(Serialize)]
struct ArchivedOrderActDto {
    revision: u64,
    actor: SubjectId,
    affordance: AffordanceId,
    #[serde(with = "bin_bytes")]
    order_payload: Vec<u8>,
    discharged_commitments: Vec<ArchivedDischargedCommitmentDto>,
}

#[derive(Serialize)]
struct ArchivedOrderBatchDto {
    items: Vec<ArchivedOrderActDto>,
    next_index: u64,
    has_more: bool,
}

#[derive(Serialize)]
struct CommitDeltaDto {
    revision: u64,
    world_id: WorldId,
    state_digest: String,
    commit_digest: String,
    effect: CommitEffectDto,
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum CommitEffectDto {
    WorldCreated {
        owner: PrincipalId,
        title: String,
        resolved: ResolvedPatchDto,
    },
    PatchAdmitted {
        resolved: ResolvedPatchDto,
    },
    Acted {
        actor: SubjectId,
        affordance: AffordanceId,
        affordance_kind: Option<AffordanceKindName>,
        event_id: EventId,
        band: usize,
        speech: Option<EntityId>,
        display: Option<EntityId>,
        order_payload_digest: Option<String>,
        invocation: InvocationViewDto,
        effects: Vec<ResolvedOpDto>,
    },
    TimeAdvanced {
        minutes: u32,
        to: FictionalMinutes,
        fulfilled: Vec<RoutineFulfilledDto>,
        pressed: Vec<PressureWrittenDto>,
    },
}

#[derive(Serialize)]
struct InvocationViewDto {
    affordance: AffordanceId,
    bindings: Vec<RoleBindingDto>,
    proposed: Vec<ProposedEffectDto>,
    speech: Option<Statement>,
    display: Option<Statement>,
    #[serde(default, skip_serializing_if = "Option::is_none", with = "opt_bin_bytes")]
    order_payload: Option<Vec<u8>>,
}

#[derive(Serialize)]
struct RoutineFulfilledDto {
    subject: SubjectId,
    key: CommitmentKey,
    next_due: FictionalMinutes,
}

#[derive(Serialize)]
struct PressureWrittenDto {
    target: SubjectId,
    source: PressureSourceViewDto,
    magnitude: PressureMagnitude,
}

#[derive(Serialize)]
struct ResolvedPatchDto {
    subjects: Vec<ResolvedSubjectDto>,
    entities: Vec<ResolvedEntityDto>,
    routes: Vec<ResolvedRouteDto>,
    affordances: Vec<ResolvedAffordanceDto>,
    facts: Vec<ResolvedFactDto>,
    channels: Vec<ResolvedChannelDto>,
    operations: Vec<ResolvedOpDto>,
}

#[derive(Serialize)]
struct ResolvedSubjectDto {
    subject_id: SubjectId,
    label: String,
    kind: SubjectKind,
    import_key: Option<ImportKey>,
    affordances: BTreeSet<AffordanceId>,
    position: Option<EntityId>,
}

#[derive(Serialize)]
struct ResolvedEntityDto {
    entity_id: EntityId,
    label: String,
    kind: EntityKind,
    container: Option<EntityId>,
    import_key: Option<ImportKey>,
}

#[derive(Serialize)]
struct ResolvedRouteDto {
    edge_id: EdgeId,
    label: String,
    from: EntityId,
    to: EntityId,
    access: AccessKindViewDto,
    cost: Cost,
    open: bool,
}

#[derive(Serialize)]
struct ResolvedAffordanceDto {
    affordance_id: AffordanceId,
    kind: AffordanceKindName,
    carries_speech: bool,
    carries_order: bool,
}

#[derive(Serialize)]
struct ResolvedFactDto {
    entity_id: EntityId,
    label: String,
    import_key: Option<ImportKey>,
    statement: Statement,
    standing: FactStandingViewDto,
}

#[derive(Serialize)]
struct ResolvedChannelDto {
    entity_id: EntityId,
    label: String,
    reach: ChannelReachDto,
    controller: Option<SubjectId>,
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum ResolvedOpDto {
    Relocate {
        subject_id: SubjectId,
        edge_id: EdgeId,
    },
    OpenRoute {
        edge_id: EdgeId,
    },
    CloseRoute {
        edge_id: EdgeId,
    },
    AlterCost {
        edge_id: EdgeId,
        cost: Cost,
    },
    Transfer {
        from: SubjectId,
        to: SubjectId,
        resource: EntityId,
        qty: Quantity,
    },
    Transform {
        holder: SubjectId,
        from_resource: EntityId,
        into_resource: EntityId,
        qty: Quantity,
    },
    Consume {
        holder: SubjectId,
        resource: EntityId,
        qty: Quantity,
    },
    Admit {
        holder: SubjectId,
        resource: EntityId,
        qty: Quantity,
    },
    Mint {
        holder: SubjectId,
        resource: EntityId,
        qty: Quantity,
    },
    Bind {
        subject: SubjectId,
        target: DependencyTargetViewDto,
    },
    Release {
        subject: SubjectId,
        target: DependencyTargetViewDto,
    },
    GrantAuthority {
        holder: SubjectId,
        grant: AuthorityGrantViewDto,
    },
    RevokeAuthority {
        holder: SubjectId,
        grant: AuthorityGrantViewDto,
    },
    OpenOffice {
        institution: SubjectId,
        office: OfficeName,
        delegated: BTreeSet<AuthorityKindName>,
    },
    CloseOffice {
        institution: SubjectId,
        office: OfficeName,
    },
    InstallIncumbent {
        institution: SubjectId,
        office: OfficeName,
        incumbent: SubjectId,
    },
    VacateOffice {
        institution: SubjectId,
        office: OfficeName,
    },
    OpenForum {
        grievance: GrievanceKindName,
        forum: SubjectId,
        standing: AuthorityTargetViewDto,
    },
    CloseForum {
        grievance: GrievanceKindName,
    },
    AcquireKnowledge {
        subject: SubjectId,
        fact: EntityId,
        source: AuthoredSourceViewDto,
        confidence: Confidence,
    },
    Communicate {
        speaker: SubjectId,
        fact: EntityId,
        to: AudienceViewDto,
    },
    Display {
        actor: SubjectId,
        fact: EntityId,
    },
    Witness {
        fact: EntityId,
        place: EntityId,
        confidence: Confidence,
    },
    Forget {
        subject: SubjectId,
        fact: EntityId,
    },
    SetReach {
        channel: EntityId,
        reach: ChannelReachDto,
    },
    SetController {
        channel: EntityId,
        controller: Option<SubjectId>,
    },
    AssertClaim {
        fact: EntityId,
        statement: Statement,
        by: SubjectId,
    },
    CreateCommitment {
        subject: SubjectId,
        key: CommitmentKey,
        kind: CommitmentKind,
        counterparty: Option<SubjectId>,
        due: FictionalMinutes,
        period: Option<TickMinutes>,
        statement: Statement,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        created_at_revision: Option<u64>,
    },
    DischargeCommitment {
        subject: SubjectId,
        key: CommitmentKey,
    },
    AdvancePressure {
        source: PressureSourceViewDto,
        target: SubjectId,
        by: PressureMagnitude,
    },
    ReducePressure {
        source: PressureSourceViewDto,
        target: SubjectId,
        by: PressureMagnitude,
    },
    ResolvePressure {
        source: PressureSourceViewDto,
        target: SubjectId,
    },
    Retire {
        subject: SubjectId,
    },
    GrantAffordance {
        subject: SubjectId,
        affordance: AffordanceId,
    },
    RevokeAffordance {
        subject: SubjectId,
        affordance: AffordanceId,
    },
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum AuthoredSourceViewDto {
    Witnessed,
    Evidenced,
}

impl From<AuthoredSource> for AuthoredSourceViewDto {
    fn from(source: AuthoredSource) -> Self {
        match source {
            AuthoredSource::Witnessed => Self::Witnessed,
            AuthoredSource::Evidenced => Self::Evidenced,
        }
    }
}

#[derive(Serialize)]
struct SubjectsAtPlaceDto {
    place: EntityId,
    subjects: Vec<SubjectId>,
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum ImportKeyTargetDto {
    Subject { id: SubjectId },
    Place { id: EntityId },
    Fact { id: EntityId },
}

#[derive(Serialize)]
struct LookupImportKeyDto {
    found: Option<ImportKeyTargetDto>,
}

#[derive(Serialize)]
struct GateCheckDto {
    holds: bool,
    failures: Vec<ActionMismatchDto>,
}

#[derive(Serialize)]
struct AffordanceCheckDto {
    granted: bool,
    holds: bool,
    failures: Vec<ActionMismatchDto>,
}

#[derive(Serialize)]
#[serde(tag = "type", content = "data", rename_all = "snake_case")]
enum ActionMismatchDto {
    UnboundRole { role: Role },
    UnknownRole { role: Role },
    DuplicateRoleBinding { role: Role },
    UnknownTarget { role: Role },
    TargetKindMismatch {
        role: Role,
        expected: RefKindDto,
        actual: RefKindDto,
    },
    ActorNotPresent { precondition: usize },
    TargetUnreachable { precondition: usize },
    InsufficientHolding { precondition: usize },
    SlotNotProposed { slot: usize },
    UnknownSlot { slot: usize },
    DuplicateSlotProposal { slot: usize },
    MagnitudeShapeMismatch { slot: usize },
    MagnitudeOverCeiling { slot: usize },
    ZeroMagnitude { slot: usize },
    SpeechRequired,
    SpeechNotCarried,
    EmptySpeech,
    EmptyDisplay,
    OrderNotCarried,
    OrderRequired,
    EmptyOrderPayload,
    OrderPayloadTooLarge,
    NotAuthorized { precondition: usize },
    NoStanding { precondition: usize },
    ActorRoleBound,
    DelegationNotMonotone { slot: usize },
    FactUnknown { precondition: usize },
    NoAudience { precondition: usize },
    CannotReach { precondition: usize },
    NotCommitted { precondition: usize },
}

impl From<ActionMismatch> for ActionMismatchDto {
    fn from(m: ActionMismatch) -> Self {
        match m {
            ActionMismatch::UnboundRole { role } => Self::UnboundRole { role },
            ActionMismatch::UnknownRole { role } => Self::UnknownRole { role },
            ActionMismatch::DuplicateRoleBinding { role } => Self::DuplicateRoleBinding { role },
            ActionMismatch::UnknownTarget { role } => Self::UnknownTarget { role },
            ActionMismatch::TargetKindMismatch {
                role,
                expected,
                actual,
            } => Self::TargetKindMismatch {
                role,
                expected: expected.into(),
                actual: actual.into(),
            },
            ActionMismatch::ActorNotPresent { precondition } => {
                Self::ActorNotPresent { precondition }
            }
            ActionMismatch::TargetUnreachable { precondition } => {
                Self::TargetUnreachable { precondition }
            }
            ActionMismatch::InsufficientHolding { precondition } => {
                Self::InsufficientHolding { precondition }
            }
            ActionMismatch::SlotNotProposed { slot } => Self::SlotNotProposed { slot },
            ActionMismatch::UnknownSlot { slot } => Self::UnknownSlot { slot },
            ActionMismatch::DuplicateSlotProposal { slot } => {
                Self::DuplicateSlotProposal { slot }
            }
            ActionMismatch::MagnitudeShapeMismatch { slot } => {
                Self::MagnitudeShapeMismatch { slot }
            }
            ActionMismatch::MagnitudeOverCeiling { slot } => Self::MagnitudeOverCeiling { slot },
            ActionMismatch::ZeroMagnitude { slot } => Self::ZeroMagnitude { slot },
            ActionMismatch::SpeechRequired => Self::SpeechRequired,
            ActionMismatch::SpeechNotCarried => Self::SpeechNotCarried,
            ActionMismatch::EmptySpeech => Self::EmptySpeech,
            ActionMismatch::EmptyDisplay => Self::EmptyDisplay,
            ActionMismatch::OrderNotCarried => Self::OrderNotCarried,
            ActionMismatch::OrderRequired => Self::OrderRequired,
            ActionMismatch::EmptyOrderPayload => Self::EmptyOrderPayload,
            ActionMismatch::OrderPayloadTooLarge => Self::OrderPayloadTooLarge,
            ActionMismatch::NotAuthorized { precondition } => Self::NotAuthorized { precondition },
            ActionMismatch::NoStanding { precondition } => Self::NoStanding { precondition },
            ActionMismatch::ActorRoleBound => Self::ActorRoleBound,
            ActionMismatch::DelegationNotMonotone { slot } => {
                Self::DelegationNotMonotone { slot }
            }
            ActionMismatch::FactUnknown { precondition } => Self::FactUnknown { precondition },
            ActionMismatch::NoAudience { precondition } => Self::NoAudience { precondition },
            ActionMismatch::CannotReach { precondition } => Self::CannotReach { precondition },
            ActionMismatch::NotCommitted { precondition } => Self::NotCommitted { precondition },
        }
    }
}

// ============================================================================
// Lowering helpers
// ============================================================================

fn lower_genesis_request(req: GenesisRequest) -> Result<(CreateWorld, AuthenticatedCaller), AbiError> {
    let owner = PrincipalId::new(req.owner);
    let grammar = match req.grammar {
        Some(g) => Some(g.into_binding()?),
        None => None,
    };
    let mut declarations = Vec::with_capacity(req.declarations.len());
    for decl in req.declarations {
        declarations.push(match decl {
            GenesisDeclarationDto::Place {
                handle,
                label,
                container,
                key,
            } => Declaration::Entity(EntityDeclaration {
                handle: DraftHandle::new(handle),
                label,
                kind: EntityKind::Place,
                container: container.map(Ref::from),
                import_key: key.into_import_key()?,
            }),
            GenesisDeclarationDto::Resource { handle, label } => {
                Declaration::Entity(EntityDeclaration {
                    handle: DraftHandle::new(handle),
                    label,
                    kind: EntityKind::Resource,
                    container: None,
                    import_key: None,
                })
            }
            GenesisDeclarationDto::Route {
                handle,
                label,
                from,
                to,
                access,
                cost,
            } => Declaration::Route(RouteDeclaration {
                handle: DraftHandle::new(handle),
                label,
                from: from.into(),
                to: to.into(),
                access: access.into(),
                cost: Cost(cost),
            }),
            GenesisDeclarationDto::Channel {
                handle,
                label,
                reach,
                controller,
            } => Declaration::Channel(ChannelDeclaration {
                handle: DraftHandle::new(handle),
                label,
                reach: reach.into(),
                controller: controller.map(Ref::from),
            }),
            GenesisDeclarationDto::Affordance {
                handle,
                kind,
                roles,
                preconditions,
                effect_slots,
                outcome_bands,
                carries_speech,
                carries_order,
            } => Declaration::Affordance(AffordanceDeclaration {
                handle: DraftHandle::new(handle),
                kind: AffordanceKindName(kind),
                roles: roles.into_iter().map(RoleSpec::from).collect(),
                preconditions: preconditions.into_iter().map(Precondition::from).collect(),
                effect_slots: effect_slots
                    .into_iter()
                    .map(EffectSlot::try_from)
                    .collect::<Result<Vec<_>, _>>()?,
                outcome_bands: outcome_bands.into_iter().map(OutcomeBand::from).collect(),
                carries_speech,
                carries_order,
            }),
            GenesisDeclarationDto::Subject {
                handle,
                label,
                kind,
                affordances,
                position,
                import_key,
            } => Declaration::Subject(SubjectDeclaration {
                handle: DraftHandle::new(handle),
                label,
                kind,
                affordances: affordances.into_iter().map(Ref::from).collect(),
                position: position.map(Ref::from),
                import_key: import_key.map(ImportKeyDto::into_import_key),
            }),
            GenesisDeclarationDto::Fact {
                handle,
                label,
                statement,
                standing,
                key,
            } => Declaration::Fact(FactDeclaration {
                handle: DraftHandle::new(handle),
                label,
                statement,
                standing: standing.into(),
                import_key: key.into_import_key()?,
            }),
        });
    }
    let operations = req
        .operations
        .into_iter()
        .map(ComponentOp::try_from)
        .collect::<Result<Vec<_>, _>>()?;
    let evidence = req.evidence.into_iter().map(EvidenceRef::new).collect();
    let patch = crate::WorldPatch {
        declarations,
        operations,
        evidence,
    };
    patch::check_patch_caps(&patch).map_err(AbiError::from)?;
    let caller = AuthenticatedCaller::verified_principal(owner.clone());
    let create = CreateWorld {
        owner,
        title: req.title,
        patch,
        grammar,
    };
    Ok((create, caller))
}

fn lower_narrative_command(command: NarrativeCommand) -> Result<CommandBody, AbiError> {
    let single_patch = |declarations, operations, evidence| -> Result<CommandBody, AbiError> {
        let patch = crate::WorldPatch {
            declarations,
            operations,
            evidence,
        };
        patch::check_patch_caps(&patch).map_err(AbiError::from)?;
        Ok(CommandBody::AdmitPatch { patch })
    };
    match command {
        NarrativeCommand::AdvanceTime { minutes } => {
            let minutes = TickMinutes::new(minutes).ok_or_else(|| {
                AbiError::new(AlStatus::BadInput, "advance time minutes must be 1..=525600")
            })?;
            Ok(CommandBody::AdvanceTime { minutes })
        }
        NarrativeCommand::RegisterSubject {
            handle,
            label,
            kind,
            affordances,
            position,
            import_key,
        } => single_patch(
            vec![Declaration::Subject(SubjectDeclaration {
                handle: DraftHandle::new(handle),
                label,
                kind,
                affordances: affordances.into_iter().map(Ref::Existing).collect(),
                position: position.map(Ref::Existing),
                import_key: import_key.map(ImportKeyDto::into_import_key),
            })],
            Vec::new(),
            Vec::new(),
        ),
        NarrativeCommand::RegisterPlace {
            handle,
            label,
            container,
            key,
        } => single_patch(
            vec![Declaration::Entity(EntityDeclaration {
                handle: DraftHandle::new(handle),
                label,
                kind: EntityKind::Place,
                container: container.map(Ref::Existing),
                import_key: key.into_import_key()?,
            })],
            Vec::new(),
            Vec::new(),
        ),
        NarrativeCommand::DeclareRoute {
            handle,
            label,
            from,
            to,
            access,
            cost,
        } => single_patch(
            vec![Declaration::Route(RouteDeclaration {
                handle: DraftHandle::new(handle),
                label,
                from: Ref::Existing(from),
                to: Ref::Existing(to),
                access: access.into(),
                cost: Cost(cost),
            })],
            Vec::new(),
            Vec::new(),
        ),
        NarrativeCommand::SetRouteOpen { route, open } => {
            let op = if open {
                ComponentOp::OpenRoute {
                    route: Ref::Existing(route),
                }
            } else {
                ComponentOp::CloseRoute {
                    route: Ref::Existing(route),
                }
            };
            single_patch(Vec::new(), vec![op], Vec::new())
        }
        NarrativeCommand::RelocateSubject { subject, route } => single_patch(
            Vec::new(),
            vec![ComponentOp::Relocate {
                subject: Ref::Existing(subject),
                via: Ref::Existing(route),
            }],
            Vec::new(),
        ),
        NarrativeCommand::OpenRouteAndRelocate { subject, route } => single_patch(
            Vec::new(),
            vec![
                ComponentOp::OpenRoute {
                    route: Ref::Existing(route),
                },
                ComponentOp::Relocate {
                    subject: Ref::Existing(subject),
                    via: Ref::Existing(route),
                },
            ],
            Vec::new(),
        ),
        NarrativeCommand::DeclareChannel {
            handle,
            label,
            reach,
            controller,
        } => single_patch(
            vec![Declaration::Channel(ChannelDeclaration {
                handle: DraftHandle::new(handle),
                label,
                reach: match reach {
                    ChannelReachDto::Subjects { members } => {
                        ReachRef::Subjects(members.into_iter().map(Ref::Existing).collect())
                    }
                    ChannelReachDto::Place { place } => ReachRef::Place(Ref::Existing(place)),
                },
                controller: controller.map(Ref::Existing),
            })],
            Vec::new(),
            Vec::new(),
        ),
        NarrativeCommand::SetChannelReach { channel, reach } => single_patch(
            Vec::new(),
            vec![ComponentOp::SetReach {
                channel: Ref::Existing(channel),
                reach: match reach {
                    ChannelReachDto::Subjects { members } => {
                        ReachRef::Subjects(members.into_iter().map(Ref::Existing).collect())
                    }
                    ChannelReachDto::Place { place } => ReachRef::Place(Ref::Existing(place)),
                },
            }],
            Vec::new(),
        ),
        NarrativeCommand::GrantAffordance {
            subject,
            affordance,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::GrantAffordance {
                subject: Ref::Existing(subject),
                affordance: Ref::Existing(affordance),
            }],
            Vec::new(),
        ),
        NarrativeCommand::RevokeAffordance {
            subject,
            affordance,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::RevokeAffordance {
                subject: Ref::Existing(subject),
                affordance: Ref::Existing(affordance),
            }],
            Vec::new(),
        ),
        NarrativeCommand::RetireSubject { subject } => single_patch(
            Vec::new(),
            vec![ComponentOp::Retire {
                subject: Ref::Existing(subject),
            }],
            Vec::new(),
        ),
        NarrativeCommand::DeclareFactsBatch { records } => {
            if records.is_empty() || records.len() > patch::MAX_PATCH_DECLARATIONS {
                return Err(AbiError::new(
                    AlStatus::BadInput,
                    format!(
                        "DeclareFactsBatch requires 1..={} records, got {}",
                        patch::MAX_PATCH_DECLARATIONS,
                        records.len()
                    ),
                ));
            }
            let mut declarations = Vec::with_capacity(records.len());
            let mut operations = Vec::new();
            let mut evidence_seen = BTreeSet::new();
            let mut evidence = Vec::new();
            for (idx, item) in records.into_iter().enumerate() {
                let handle = DraftHandle::new(
                    item.handle
                        .unwrap_or_else(|| format!("batch_fact_{idx}")),
                );
                for ev in item.evidence {
                    if evidence_seen.insert(ev.clone()) {
                        evidence.push(EvidenceRef::new(ev));
                    }
                }
                let is_canonical = matches!(item.standing, FactBatchStandingDto::Canonical { .. });
                let standing = match item.standing {
                    FactBatchStandingDto::Canonical { evidence: ev } => FactStandingRef::Canonical {
                        evidence: EvidenceRef::new(ev),
                    },
                    FactBatchStandingDto::Claimed { by } => FactStandingRef::Claimed {
                        by: Ref::Existing(by),
                    },
                    FactBatchStandingDto::Ruled => FactStandingRef::Ruled,
                };
                if let Some(place) = item.witness_at {
                    operations.push(ComponentOp::Witness {
                        fact: Ref::Draft(handle.clone()),
                        place: Ref::Existing(place),
                        confidence: item.confidence,
                    });
                }
                let acquire_source = if is_canonical {
                    AuthoredSource::Evidenced
                } else {
                    AuthoredSource::Witnessed
                };
                for subject in item.deliver_to {
                    operations.push(ComponentOp::AcquireKnowledge {
                        subject: Ref::Existing(subject),
                        fact: Ref::Draft(handle.clone()),
                        source: acquire_source,
                        confidence: item.confidence,
                    });
                }
                declarations.push(Declaration::Fact(FactDeclaration {
                    handle,
                    label: item.label,
                    statement: item.statement,
                    standing,
                    import_key: item.key.into_import_key()?,
                }));
            }
            single_patch(declarations, operations, evidence)
        }
        NarrativeCommand::AcquireKnowledge {
            subject,
            fact,
            source,
            confidence,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::AcquireKnowledge {
                subject: Ref::Existing(subject),
                fact: Ref::Existing(fact),
                source: source.into(),
                confidence,
            }],
            Vec::new(),
        ),
        NarrativeCommand::CommunicateFact { speaker, fact, to } => single_patch(
            Vec::new(),
            vec![ComponentOp::Communicate {
                speaker: Ref::Existing(speaker),
                fact: Ref::Existing(fact),
                to: to.into(),
            }],
            Vec::new(),
        ),
        NarrativeCommand::WitnessFactAtPlace {
            fact,
            place,
            confidence,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::Witness {
                fact: Ref::Existing(fact),
                place: Ref::Existing(place),
                confidence,
            }],
            Vec::new(),
        ),
        NarrativeCommand::ForgetKnowledge { subject, fact } => single_patch(
            Vec::new(),
            vec![ComponentOp::Forget {
                subject: Ref::Existing(subject),
                fact: Ref::Existing(fact),
            }],
            Vec::new(),
        ),
        NarrativeCommand::ForgetKnowledgeBatch { subject, facts } => {
            if facts.is_empty() || facts.len() > patch::MAX_PATCH_OPERATIONS {
                return Err(AbiError::new(
                    AlStatus::BadInput,
                    format!(
                        "ForgetKnowledgeBatch requires 1..={} facts, got {}",
                        patch::MAX_PATCH_OPERATIONS,
                        facts.len()
                    ),
                ));
            }
            let ops = facts
                .into_iter()
                .map(|fact| ComponentOp::Forget {
                    subject: Ref::Existing(subject),
                    fact: Ref::Existing(fact),
                })
                .collect();
            single_patch(Vec::new(), ops, Vec::new())
        }
        NarrativeCommand::GrantAuthority { holder, kind, over } => single_patch(
            Vec::new(),
            vec![ComponentOp::GrantAuthority {
                holder: Ref::Existing(holder),
                grant: AuthorityGrantRef {
                    kind: AuthorityKindName(kind),
                    over: over.into(),
                },
            }],
            Vec::new(),
        ),
        NarrativeCommand::RevokeAuthority { holder, kind, over } => single_patch(
            Vec::new(),
            vec![ComponentOp::RevokeAuthority {
                holder: Ref::Existing(holder),
                grant: AuthorityGrantRef {
                    kind: AuthorityKindName(kind),
                    over: over.into(),
                },
            }],
            Vec::new(),
        ),
        NarrativeCommand::OpenOffice {
            institution,
            office,
            delegated,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::OpenOffice {
                institution: Ref::Existing(institution),
                office: OfficeName(office),
                delegated: delegated.into_iter().map(AuthorityKindName).collect(),
            }],
            Vec::new(),
        ),
        NarrativeCommand::CloseOffice {
            institution,
            office,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::CloseOffice {
                institution: Ref::Existing(institution),
                office: OfficeName(office),
            }],
            Vec::new(),
        ),
        NarrativeCommand::InstallIncumbent {
            institution,
            office,
            incumbent,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::InstallIncumbent {
                institution: Ref::Existing(institution),
                office: OfficeName(office),
                incumbent: Ref::Existing(incumbent),
            }],
            Vec::new(),
        ),
        NarrativeCommand::VacateOffice {
            institution,
            office,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::VacateOffice {
                institution: Ref::Existing(institution),
                office: OfficeName(office),
            }],
            Vec::new(),
        ),
        NarrativeCommand::OpenForum {
            grievance,
            forum,
            standing,
        } => single_patch(
            Vec::new(),
            vec![ComponentOp::OpenForum {
                grievance: GrievanceKindName(grievance),
                forum: Ref::Existing(forum),
                standing: standing.into(),
            }],
            Vec::new(),
        ),
        NarrativeCommand::CloseForum { grievance } => single_patch(
            Vec::new(),
            vec![ComponentOp::CloseForum {
                grievance: GrievanceKindName(grievance),
            }],
            Vec::new(),
        ),
        NarrativeCommand::CreateCommitment {
            subject,
            counterparty,
            kind,
            due,
            period,
            checks,
            statement,
        } => {
            let period = match period {
                Some(p) => Some(TickMinutes::new(p).ok_or_else(|| {
                    AbiError::new(AlStatus::BadInput, "commitment period must be 1..=525600")
                })?),
                None => None,
            };
            single_patch(
                Vec::new(),
                vec![ComponentOp::CreateCommitment {
                    subject: Ref::Existing(subject),
                    counterparty: counterparty.map(Ref::Existing),
                    kind,
                    due: FictionalMinutes(due),
                    period,
                    checks: checks
                        .into_iter()
                        .map(BoundPreconditionDto::into_precondition_ref)
                        .collect::<Result<Vec<_>, _>>()?,
                    statement,
                }],
                Vec::new(),
            )
        }
        NarrativeCommand::DischargeCommitment { subject, key } => single_patch(
            Vec::new(),
            vec![ComponentOp::DischargeCommitment {
                subject: Ref::Existing(subject),
                key,
            }],
            Vec::new(),
        ),
        NarrativeCommand::BindDependency { subject, target } => single_patch(
            Vec::new(),
            vec![ComponentOp::Bind {
                subject: Ref::Existing(subject),
                target: target.into(),
            }],
            Vec::new(),
        ),
        NarrativeCommand::ReleaseDependency { subject, target } => single_patch(
            Vec::new(),
            vec![ComponentOp::Release {
                subject: Ref::Existing(subject),
                target: target.into(),
            }],
            Vec::new(),
        ),
        NarrativeCommand::AdvancePressure { source, target, by } => single_patch(
            Vec::new(),
            vec![ComponentOp::AdvancePressure {
                source: source.into(),
                target: Ref::Existing(target),
                by: PressureMagnitude(by),
            }],
            Vec::new(),
        ),
        NarrativeCommand::ReducePressure { source, target, by } => single_patch(
            Vec::new(),
            vec![ComponentOp::ReducePressure {
                source: source.into(),
                target: Ref::Existing(target),
                by: PressureMagnitude(by),
            }],
            Vec::new(),
        ),
        NarrativeCommand::ResolvePressure { source, target } => single_patch(
            Vec::new(),
            vec![ComponentOp::ResolvePressure {
                source: source.into(),
                target: Ref::Existing(target),
            }],
            Vec::new(),
        ),
        NarrativeCommand::Act {
            actor,
            affordance,
            bindings,
            proposed,
            speech,
            display,
            order_payload,
        } => Ok(CommandBody::Act {
            actor,
            invocation: DecisionInvocation {
                affordance,
                bindings: bindings.into_iter().map(RoleBinding::from).collect(),
                proposed: proposed.into_iter().map(ProposedEffect::from).collect(),
                speech,
                display,
                order_payload,
            },
        }),
    }
}

fn lower_resolved_op(op: &ResolvedOp) -> ResolvedOpDto {
    match op {
        ResolvedOp::Relocate {
            subject_id,
            edge_id,
        } => ResolvedOpDto::Relocate {
            subject_id: *subject_id,
            edge_id: *edge_id,
        },
        ResolvedOp::OpenRoute { edge_id } => ResolvedOpDto::OpenRoute { edge_id: *edge_id },
        ResolvedOp::CloseRoute { edge_id } => ResolvedOpDto::CloseRoute { edge_id: *edge_id },
        ResolvedOp::AlterCost { edge_id, cost } => ResolvedOpDto::AlterCost {
            edge_id: *edge_id,
            cost: *cost,
        },
        ResolvedOp::Transfer {
            from,
            to,
            resource,
            qty,
        } => ResolvedOpDto::Transfer {
            from: *from,
            to: *to,
            resource: *resource,
            qty: *qty,
        },
        ResolvedOp::Transform {
            holder,
            from_resource,
            into_resource,
            qty,
        } => ResolvedOpDto::Transform {
            holder: *holder,
            from_resource: *from_resource,
            into_resource: *into_resource,
            qty: *qty,
        },
        ResolvedOp::Consume {
            holder,
            resource,
            qty,
        } => ResolvedOpDto::Consume {
            holder: *holder,
            resource: *resource,
            qty: *qty,
        },
        ResolvedOp::Admit {
            holder,
            resource,
            qty,
            evidence: _,
        } => ResolvedOpDto::Admit {
            holder: *holder,
            resource: *resource,
            qty: *qty,
        },
        ResolvedOp::Mint {
            holder,
            resource,
            qty,
        } => ResolvedOpDto::Mint {
            holder: *holder,
            resource: *resource,
            qty: *qty,
        },
        ResolvedOp::Bind { subject, target } => ResolvedOpDto::Bind {
            subject: *subject,
            target: (*target).into(),
        },
        ResolvedOp::Release { subject, target } => ResolvedOpDto::Release {
            subject: *subject,
            target: (*target).into(),
        },
        ResolvedOp::GrantAuthority { holder, grant } => ResolvedOpDto::GrantAuthority {
            holder: *holder,
            grant: grant.into(),
        },
        ResolvedOp::RevokeAuthority { holder, grant } => ResolvedOpDto::RevokeAuthority {
            holder: *holder,
            grant: grant.into(),
        },
        ResolvedOp::OpenOffice {
            institution,
            office,
            delegated,
        } => ResolvedOpDto::OpenOffice {
            institution: *institution,
            office: office.clone(),
            delegated: delegated.clone(),
        },
        ResolvedOp::CloseOffice {
            institution,
            office,
        } => ResolvedOpDto::CloseOffice {
            institution: *institution,
            office: office.clone(),
        },
        ResolvedOp::InstallIncumbent {
            institution,
            office,
            incumbent,
        } => ResolvedOpDto::InstallIncumbent {
            institution: *institution,
            office: office.clone(),
            incumbent: *incumbent,
        },
        ResolvedOp::VacateOffice {
            institution,
            office,
        } => ResolvedOpDto::VacateOffice {
            institution: *institution,
            office: office.clone(),
        },
        ResolvedOp::OpenForum {
            grievance,
            forum,
            standing,
        } => ResolvedOpDto::OpenForum {
            grievance: grievance.clone(),
            forum: *forum,
            standing: (*standing).into(),
        },
        ResolvedOp::CloseForum { grievance } => ResolvedOpDto::CloseForum {
            grievance: grievance.clone(),
        },
        ResolvedOp::AcquireKnowledge {
            subject,
            fact,
            source,
            confidence,
        } => ResolvedOpDto::AcquireKnowledge {
            subject: *subject,
            fact: *fact,
            source: (*source).into(),
            confidence: *confidence,
        },
        ResolvedOp::Communicate { speaker, fact, to } => ResolvedOpDto::Communicate {
            speaker: *speaker,
            fact: *fact,
            to: (*to).into(),
        },
        ResolvedOp::Display { actor, fact } => ResolvedOpDto::Display {
            actor: *actor,
            fact: *fact,
        },
        ResolvedOp::Witness {
            fact,
            place,
            confidence,
        } => ResolvedOpDto::Witness {
            fact: *fact,
            place: *place,
            confidence: *confidence,
        },
        ResolvedOp::Forget { subject, fact } => ResolvedOpDto::Forget {
            subject: *subject,
            fact: *fact,
        },
        ResolvedOp::SetReach { channel, reach } => ResolvedOpDto::SetReach {
            channel: *channel,
            reach: reach.clone().into(),
        },
        ResolvedOp::SetController {
            channel,
            controller,
        } => ResolvedOpDto::SetController {
            channel: *channel,
            controller: *controller,
        },
        ResolvedOp::AssertClaim {
            fact,
            statement,
            by,
        } => ResolvedOpDto::AssertClaim {
            fact: *fact,
            statement: statement.clone(),
            by: *by,
        },
        ResolvedOp::CreateCommitment {
            subject,
            key,
            commitment,
        } => ResolvedOpDto::CreateCommitment {
            subject: *subject,
            key: *key,
            kind: commitment.kind,
            counterparty: commitment.counterparty,
            due: commitment.due,
            period: commitment.period,
            statement: commitment.statement.clone(),
            created_at_revision: None,
        },
        ResolvedOp::DischargeCommitment { subject, key } => ResolvedOpDto::DischargeCommitment {
            subject: *subject,
            key: *key,
        },
        ResolvedOp::AdvancePressure { source, target, by } => ResolvedOpDto::AdvancePressure {
            source: (*source).into(),
            target: *target,
            by: *by,
        },
        ResolvedOp::ReducePressure { source, target, by } => ResolvedOpDto::ReducePressure {
            source: (*source).into(),
            target: *target,
            by: *by,
        },
        ResolvedOp::ResolvePressure { source, target } => ResolvedOpDto::ResolvePressure {
            source: (*source).into(),
            target: *target,
        },
        ResolvedOp::Retire { subject } => ResolvedOpDto::Retire { subject: *subject },
        ResolvedOp::GrantAffordance {
            subject,
            affordance,
        } => ResolvedOpDto::GrantAffordance {
            subject: *subject,
            affordance: *affordance,
        },
        ResolvedOp::RevokeAffordance {
            subject,
            affordance,
        } => ResolvedOpDto::RevokeAffordance {
            subject: *subject,
            affordance: *affordance,
        },
    }
}

fn lower_resolved_patch(resolved: &ResolvedPatch) -> ResolvedPatchDto {
    ResolvedPatchDto {
        subjects: resolved
            .subjects
            .iter()
            .map(|s| ResolvedSubjectDto {
                subject_id: s.subject_id,
                label: s.subject.label.clone(),
                kind: s.subject.kind,
                import_key: s.subject.import_key.clone(),
                affordances: s.affordances.clone(),
                position: s.position.map(|p| p.place),
            })
            .collect(),
        entities: resolved
            .entities
            .iter()
            .map(|e| ResolvedEntityDto {
                entity_id: e.entity_id,
                label: e.entity.label.clone(),
                kind: e.entity.kind,
                container: e.entity.container,
                import_key: e.entity.import_key.clone(),
            })
            .collect(),
        routes: resolved
            .routes
            .iter()
            .map(|r| {
                let (from, to) = r.edge.endpoints();
                ResolvedRouteDto {
                    edge_id: r.edge_id,
                    label: r.edge.label().to_owned(),
                    from,
                    to,
                    access: r.edge.access().into(),
                    cost: r.edge.cost(),
                    open: r.edge.is_open(),
                }
            })
            .collect(),
        affordances: resolved
            .affordances
            .iter()
            .map(|a| ResolvedAffordanceDto {
                affordance_id: a.affordance_id,
                kind: a.affordance.kind.clone(),
                carries_speech: a.affordance.carries_speech,
                carries_order: a.affordance.carries_order,
            })
            .collect(),
        facts: resolved
            .facts
            .iter()
            .map(|f| ResolvedFactDto {
                entity_id: f.entity_id,
                label: f.entity.label.clone(),
                import_key: f.entity.import_key.clone(),
                statement: f.fact.statement.clone(),
                standing: match &f.fact.standing {
                    FactStanding::Canonical { .. } => FactStandingViewDto::Canonical,
                    FactStanding::Claimed { by } => FactStandingViewDto::Claimed { by: *by },
                    FactStanding::Ruled => FactStandingViewDto::Ruled,
                },
            })
            .collect(),
        channels: resolved
            .channels
            .iter()
            .map(|c| ResolvedChannelDto {
                entity_id: c.entity_id,
                label: c.entity.label.clone(),
                reach: c.channel.reach.clone().into(),
                controller: c.channel.controller,
            })
            .collect(),
        operations: resolved.operations.iter().map(lower_resolved_op).collect(),
    }
}

fn lower_commit_delta(kernel: &WorldKernel, commit: &WorldCommit) -> CommitDeltaDto {
    let effect = match &commit.effect {
        WorldEffect::WorldCreated {
            owner,
            title,
            resolved,
        } => CommitEffectDto::WorldCreated {
            owner: owner.clone(),
            title: title.clone(),
            resolved: lower_resolved_patch(resolved),
        },
        WorldEffect::PatchAdmitted { resolved } => CommitEffectDto::PatchAdmitted {
            resolved: lower_resolved_patch(resolved),
        },
        WorldEffect::Acted { invocation, event } => {
            let affordance_kind = kernel
                .state
                .affordance_catalog
                .get(&event.affordance)
                .map(|entry| entry.kind.clone());
            CommitEffectDto::Acted {
                actor: event.actor,
                affordance: event.affordance,
                affordance_kind,
                event_id: event.id,
                band: event.band,
                speech: event.speech,
                display: event.display,
                order_payload_digest: event.order_payload_digest.clone(),
                invocation: InvocationViewDto {
                    affordance: invocation.affordance,
                    bindings: invocation.bindings.iter().map(RoleBindingDto::from).collect(),
                    proposed: invocation
                        .proposed
                        .iter()
                        .map(ProposedEffectDto::from)
                        .collect(),
                    speech: invocation.speech.clone(),
                    display: invocation.display.clone(),
                    order_payload: invocation.order_payload.clone(),
                },
                effects: event.effects.iter().map(lower_resolved_op).collect(),
            }
        }
        WorldEffect::TimeAdvanced {
            minutes,
            to,
            motion,
        } => CommitEffectDto::TimeAdvanced {
            minutes: minutes.minutes(),
            to: *to,
            fulfilled: motion
                .fulfilled
                .iter()
                .map(|r| RoutineFulfilledDto {
                    subject: r.subject,
                    key: r.key,
                    next_due: r.next_due,
                })
                .collect(),
            pressed: motion
                .pressed
                .iter()
                .map(|p| PressureWrittenDto {
                    target: p.target,
                    source: p.source.into(),
                    magnitude: p.magnitude,
                })
                .collect(),
        },
    };
    CommitDeltaDto {
        revision: commit.resulting_revision,
        world_id: commit.world_id,
        state_digest: commit.resulting_state_digest.clone(),
        commit_digest: commit.digest.clone(),
        effect,
    }
}

fn place_container_depth(
    entity_id: EntityId,
    entities: &BTreeMap<EntityId, &crate::EntityRecord>,
) -> usize {
    let mut depth = 0usize;
    let mut cursor = entities.get(&entity_id).and_then(|e| e.container);
    while let Some(parent) = cursor {
        depth += 1;
        if depth > entities.len() {
            break;
        }
        cursor = entities.get(&parent).and_then(|e| e.container);
    }
    depth
}

fn lower_checkpoint_world_created(
    cp: &crate::journal::JournalCheckpoint,
    revision: u64,
) -> CommitDeltaDto {
    let entities_by_id: BTreeMap<EntityId, &crate::EntityRecord> =
        cp.entities.iter().map(|(id, rec)| (*id, rec)).collect();
    let positions_by_id: BTreeMap<SubjectId, crate::Position> =
        cp.positions.iter().copied().collect();
    let grants_by_id: BTreeMap<SubjectId, BTreeSet<AffordanceId>> = cp
        .affordance_grants
        .iter()
        .map(|(s, list)| (*s, list.iter().copied().collect()))
        .collect();
    let active_commitment_keys: BTreeSet<(SubjectId, CommitmentKey)> = cp
        .retained_order_groups
        .iter()
        .flat_map(|group| group.commitments.iter().copied())
        .collect();
    let commitment_created_at: BTreeMap<(SubjectId, CommitmentKey), u64> =
        cp.commitment_created_at.iter().copied().collect();

    let mut non_fact_entities: Vec<(usize, EntityId, &crate::EntityRecord)> = cp
        .entities
        .iter()
        .filter(|(_, rec)| matches!(rec.kind, EntityKind::Place | EntityKind::Resource))
        .map(|(id, rec)| {
            let depth = if rec.kind == EntityKind::Place {
                place_container_depth(*id, &entities_by_id)
            } else {
                usize::MAX
            };
            (depth, *id, rec)
        })
        .collect();
    non_fact_entities.sort_by_key(|(depth, id, _)| (*depth, *id));

    let entities: Vec<ResolvedEntityDto> = non_fact_entities
        .into_iter()
        .map(|(_, id, rec)| ResolvedEntityDto {
            entity_id: id,
            label: rec.label.clone(),
            kind: rec.kind,
            container: rec.container,
            import_key: rec.import_key.clone(),
        })
        .collect();

    let subjects: Vec<ResolvedSubjectDto> = cp
        .subjects
        .iter()
        .map(|(id, subj)| ResolvedSubjectDto {
            subject_id: *id,
            label: subj.label.clone(),
            kind: subj.kind,
            import_key: subj.import_key.clone(),
            affordances: grants_by_id.get(id).cloned().unwrap_or_default(),
            position: positions_by_id.get(id).map(|p| p.place),
        })
        .collect();

    let routes: Vec<ResolvedRouteDto> = cp
        .edges
        .iter()
        .map(|(id, edge)| {
            let (from, to) = edge.endpoints();
            ResolvedRouteDto {
                edge_id: *id,
                label: edge.label().to_owned(),
                from,
                to,
                access: edge.access().into(),
                cost: edge.cost(),
                open: edge.is_open(),
            }
        })
        .collect();

    let affordances: Vec<ResolvedAffordanceDto> = cp
        .affordance_catalog
        .iter()
        .map(|(id, aff)| ResolvedAffordanceDto {
            affordance_id: *id,
            kind: aff.kind.clone(),
            carries_speech: aff.carries_speech,
            carries_order: aff.carries_order,
        })
        .collect();

    let facts: Vec<ResolvedFactDto> = cp
        .facts
        .iter()
        .filter_map(|(id, fact)| {
            let ent = entities_by_id.get(id)?;
            Some(ResolvedFactDto {
                entity_id: *id,
                label: ent.label.clone(),
                import_key: ent.import_key.clone(),
                statement: fact.statement.clone(),
                standing: match &fact.standing {
                    FactStanding::Canonical { .. } => FactStandingViewDto::Canonical,
                    FactStanding::Claimed { by } => FactStandingViewDto::Claimed { by: *by },
                    FactStanding::Ruled => FactStandingViewDto::Ruled,
                },
            })
        })
        .collect();

    let channels: Vec<ResolvedChannelDto> = cp
        .channels
        .iter()
        .filter_map(|(id, chan)| {
            let ent = entities_by_id.get(id)?;
            Some(ResolvedChannelDto {
                entity_id: *id,
                label: ent.label.clone(),
                reach: chan.reach.clone().into(),
                controller: chan.controller,
            })
        })
        .collect();

    let mut operations = Vec::new();
    for (holder, rows) in &cp.holdings {
        for (resource, qty) in rows {
            operations.push(ResolvedOpDto::Mint {
                holder: *holder,
                resource: *resource,
                qty: *qty,
            });
        }
    }
    for (inst, offices) in &cp.selection {
        for (office_name, office) in offices {
            operations.push(ResolvedOpDto::OpenOffice {
                institution: *inst,
                office: office_name.clone(),
                delegated: office.delegated.clone(),
            });
            if let Some(incumbent) = office.incumbent {
                operations.push(ResolvedOpDto::InstallIncumbent {
                    institution: *inst,
                    office: office_name.clone(),
                    incumbent,
                });
            }
        }
    }
    for (holder, grants) in &cp.authority {
        for grant in grants {
            operations.push(ResolvedOpDto::GrantAuthority {
                holder: *holder,
                grant: grant.into(),
            });
        }
    }
    for (grievance, forum) in &cp.redress {
        operations.push(ResolvedOpDto::OpenForum {
            grievance: grievance.clone(),
            forum: forum.forum,
            standing: forum.standing.into(),
        });
    }
    for (subject, targets) in &cp.dependencies {
        for target in targets {
            operations.push(ResolvedOpDto::Bind {
                subject: *subject,
                target: (*target).into(),
            });
        }
    }
    for ((subject, fact), held) in &cp.knowledge {
        let source = match held.source {
            KnowledgeSource::Evidenced => AuthoredSource::Evidenced,
            KnowledgeSource::Witnessed
            | KnowledgeSource::Told { .. }
            | KnowledgeSource::Seen { .. } => AuthoredSource::Witnessed,
        };
        operations.push(ResolvedOpDto::AcquireKnowledge {
            subject: *subject,
            fact: *fact,
            source: source.into(),
            confidence: held.confidence,
        });
    }
    for (target, rows) in &cp.pressures {
        for (source, mag) in rows {
            operations.push(ResolvedOpDto::AdvancePressure {
                source: (*source).into(),
                target: *target,
                by: *mag,
            });
        }
    }
    for (subject, commitments) in &cp.commitments {
        for (key, commitment) in commitments {
            if active_commitment_keys.contains(&(*subject, *key)) {
                continue;
            }
            operations.push(ResolvedOpDto::CreateCommitment {
                subject: *subject,
                key: *key,
                kind: commitment.kind,
                counterparty: commitment.counterparty,
                due: commitment.due,
                period: commitment.period,
                statement: commitment.statement.clone(),
                created_at_revision: commitment_created_at.get(&(*subject, *key)).copied(),
            });
        }
    }
    for (subject_id, subject) in &cp.subjects {
        if subject.retired {
            operations.push(ResolvedOpDto::Retire {
                subject: *subject_id,
            });
        }
    }

    CommitDeltaDto {
        revision,
        world_id: cp.header.world_id,
        state_digest: cp.state_digest.clone(),
        commit_digest: cp.last_commit_digest.clone().unwrap_or_default(),
        effect: CommitEffectDto::WorldCreated {
            owner: cp.header.owner.clone(),
            title: cp.header.title.clone(),
            resolved: ResolvedPatchDto {
                subjects,
                entities,
                routes,
                affordances,
                facts,
                channels,
                operations,
            },
        },
    }
}

fn lower_retained_act(
    kernel: &WorldKernel,
    cp: &crate::journal::JournalCheckpoint,
    act: &crate::journal::RetainedAct,
    revision: u64,
) -> CommitDeltaDto {
    let affordance_kind = kernel
        .state
        .affordance_catalog
        .get(&act.event.affordance)
        .map(|entry| entry.kind.clone());
    CommitDeltaDto {
        revision,
        world_id: cp.header.world_id,
        state_digest: act.state_digest.clone(),
        commit_digest: act.commit_digest.clone(),
        effect: CommitEffectDto::Acted {
            actor: act.event.actor,
            affordance: act.event.affordance,
            affordance_kind,
            event_id: act.event.id,
            band: act.event.band,
            speech: act.event.speech,
            display: act.event.display,
            order_payload_digest: act.event.order_payload_digest.clone(),
            invocation: InvocationViewDto {
                affordance: act.invocation.affordance,
                bindings: act
                    .invocation
                    .bindings
                    .iter()
                    .map(RoleBindingDto::from)
                    .collect(),
                proposed: act
                    .invocation
                    .proposed
                    .iter()
                    .map(ProposedEffectDto::from)
                    .collect(),
                speech: act.invocation.speech.clone(),
                display: act.invocation.display.clone(),
                order_payload: act.invocation.order_payload.clone(),
            },
            // Component side-effects are already folded into the baseline WorldCreated delta.
            effects: Vec::new(),
        },
    }
}

fn lower_checkpoint_commitment_patch(
    cp: &crate::journal::JournalCheckpoint,
    commitments: &[(SubjectId, CommitmentKey)],
    revision: u64,
) -> CommitDeltaDto {
    let commitment_created_at: BTreeMap<(SubjectId, CommitmentKey), u64> =
        cp.commitment_created_at.iter().copied().collect();
    let mut operations = Vec::with_capacity(commitments.len());
    for &(subject, key) in commitments {
        if let Some((_, list)) = cp.commitments.iter().find(|(s, _)| *s == subject)
            && let Some((_, commitment)) = list.iter().find(|(k, _)| *k == key)
        {
            operations.push(ResolvedOpDto::CreateCommitment {
                subject,
                key,
                kind: commitment.kind,
                counterparty: commitment.counterparty,
                due: commitment.due,
                period: commitment.period,
                statement: commitment.statement.clone(),
                created_at_revision: commitment_created_at.get(&(subject, key)).copied(),
            });
        }
    }
    CommitDeltaDto {
        revision,
        world_id: cp.header.world_id,
        state_digest: cp.state_digest.clone(),
        commit_digest: cp.last_commit_digest.clone().unwrap_or_default(),
        effect: CommitEffectDto::PatchAdmitted {
            resolved: ResolvedPatchDto {
                subjects: Vec::new(),
                entities: Vec::new(),
                routes: Vec::new(),
                affordances: Vec::new(),
                facts: Vec::new(),
                channels: Vec::new(),
                operations,
            },
        },
    }
}

enum PreambleSlot<'a> {
    WorldCreated,
    RetainedAct(&'a crate::journal::RetainedAct),
    CommitmentPatch(&'a [(SubjectId, CommitmentKey)]),
}

fn pull_deltas_for_checkpoint(
    kernel: &WorldKernel,
    cp: &crate::journal::JournalCheckpoint,
    from_revision: u64,
    max_usize: usize,
) -> DeltaBatchDto {
    let tail = kernel.journal.tail_commits();
    let total = kernel.journal.commit_count_u64();
    if from_revision == total {
        return DeltaBatchDto {
            commits: Vec::new(),
            next_revision: total,
            has_more: false,
        };
    }

    let mut slots = Vec::with_capacity(cp.preamble_len());
    slots.push(PreambleSlot::WorldCreated);
    for group in &cp.retained_order_groups {
        slots.push(PreambleSlot::RetainedAct(&group.act));
        if !group.commitments.is_empty() {
            slots.push(PreambleSlot::CommitmentPatch(&group.commitments));
        }
    }

    let preamble_len = slots.len() as u64;
    let start_rev = cp.revision.saturating_add(1).saturating_sub(preamble_len);
    let effective_from = from_revision.max(start_rev);
    let end_rev = effective_from
        .saturating_add(max_usize as u64)
        .min(total);

    let mut commits = Vec::with_capacity((end_rev - effective_from) as usize);
    for rev in effective_from..end_rev {
        if rev <= cp.revision {
            let slot_idx = (rev - start_rev) as usize;
            match slots[slot_idx] {
                PreambleSlot::WorldCreated => {
                    commits.push(lower_checkpoint_world_created(cp, rev));
                }
                PreambleSlot::RetainedAct(retained) => {
                    commits.push(lower_retained_act(kernel, cp, retained, rev));
                }
                PreambleSlot::CommitmentPatch(commitments) => {
                    commits.push(lower_checkpoint_commitment_patch(cp, commitments, rev));
                }
            }
        } else {
            let tail_idx = (rev - cp.revision - 1) as usize;
            commits.push(lower_commit_delta(kernel, &tail[tail_idx]));
        }
    }

    let next_revision = effective_from + commits.len() as u64;
    let has_more = next_revision < total;
    DeltaBatchDto {
        commits,
        next_revision,
        has_more,
    }
}

fn pull_archived_orders(
    kernel: &WorldKernel,
    from_index: u64,
    max_items: u32,
) -> Result<ArchivedOrderBatchDto, AbiError> {
    let max_usize = max_items as usize;
    if max_items == 0 || max_usize > MAX_DELTA_BATCH {
        return Err(AbiError::new(
            AlStatus::BadInput,
            format!("max_items must be 1..={MAX_DELTA_BATCH}, got {max_items}"),
        ));
    }
    let Some(cp) = kernel.journal.base_checkpoint() else {
        if from_index > 0 {
            return Err(AbiError::new(
                AlStatus::BadInput,
                format!("from_index {from_index} exceeds archived order count 0"),
            ));
        }
        return Ok(ArchivedOrderBatchDto {
            items: Vec::new(),
            next_index: 0,
            has_more: false,
        });
    };

    let mut all_refs: Vec<(
        u64,
        SubjectId,
        AffordanceId,
        &[u8],
        &[crate::journal::ArchivedDischargedCommitment],
    )> = Vec::with_capacity(cp.archived_order_acts.len());
    for archived in &cp.archived_order_acts {
        all_refs.push((
            archived.revision,
            archived.actor,
            archived.affordance,
            archived.order_payload.as_slice(),
            archived.discharged_commitments.as_slice(),
        ));
    }
    for group in &cp.retained_order_groups {
        if !group.discharged_commitments.is_empty()
            && let Some(payload) = &group.act.invocation.order_payload
        {
            all_refs.push((
                group.act.revision,
                group.act.event.actor,
                group.act.event.affordance,
                payload.as_slice(),
                group.discharged_commitments.as_slice(),
            ));
        }
    }
    all_refs.sort_by_key(|(rev, ..)| *rev);

    let total = all_refs.len() as u64;
    if from_index > total {
        return Err(AbiError::new(
            AlStatus::BadInput,
            format!("from_index {from_index} exceeds archived order count {total}"),
        ));
    }
    if from_index == total {
        return Ok(ArchivedOrderBatchDto {
            items: Vec::new(),
            next_index: total,
            has_more: false,
        });
    }

    const MAX_PAGE_PAYLOAD_BYTES: usize = 512 * 1024;
    let start = from_index as usize;
    let mut items = Vec::new();
    let mut approx_bytes = 0usize;
    for &(revision, actor, affordance, payload, discharged) in &all_refs[start..] {
        let entry_est = 160
            + payload.len()
            + discharged
                .iter()
                .map(|dc| 96 + dc.statement.as_str().len())
                .sum::<usize>();
        if !items.is_empty()
            && (items.len() >= max_usize || approx_bytes + entry_est > MAX_PAGE_PAYLOAD_BYTES)
        {
            break;
        }
        items.push(ArchivedOrderActDto {
            revision,
            actor,
            affordance,
            order_payload: payload.to_vec(),
            discharged_commitments: discharged
                .iter()
                .map(|dc| ArchivedDischargedCommitmentDto {
                    subject: dc.subject,
                    key: dc.key,
                    statement: dc.statement.clone(),
                })
                .collect(),
        });
        approx_bytes += entry_est;
    }

    let next_index = from_index + items.len() as u64;
    let has_more = next_index < total;
    Ok(ArchivedOrderBatchDto {
        items,
        next_index,
        has_more,
    })
}

fn head_dto(kernel: &WorldKernel) -> HeadDto {
    HeadDto {
        world_id: kernel.state.header.world_id,
        revision: kernel.state.revision,
        now: kernel.state.header.now,
        state_digest: kernel.state.state_digest.clone(),
        last_commit_digest: kernel.state.last_commit_digest.clone(),
        time_advance_count: kernel.journal.time_advance_count(),
    }
}

fn lower_observer_snapshot(
    kernel: &WorldKernel,
    actor: SubjectId,
) -> Result<ObserverSnapshotDto, AbiError> {
    let Some(snap) = crate::subject_snapshot(&kernel.state, &kernel.journal, actor)
        .map_err(AbiError::from)?
    else {
        return Err(AbiError::new(
            AlStatus::UnknownEntity,
            "unknown actor subject",
        ));
    };
    let favors = crate::favors_owed_to(&kernel.state, actor);
    let grammar = kernel.state.header.grammar.as_ref();
    let mut affordances = Vec::with_capacity(snap.affordances.len());
    for aff_id in snap.affordances {
        let entry = kernel.state.affordance_catalog.get(&aff_id).ok_or_else(|| {
            AbiError::new(
                AlStatus::InternalInvariant,
                "granted affordance missing from catalog",
            )
        })?;
        let render_path = grammar
            .and_then(|g| g.verb(&entry.kind.0))
            .map(|v| v.render_path);
        affordances.push(ObserverAffordanceDto {
            id: aff_id,
            kind: entry.kind.clone(),
            roles: entry.roles.iter().map(RoleSpecDto::from).collect(),
            carries_speech: entry.carries_speech,
            carries_order: entry.carries_order,
            render_path,
        });
    }
    let routes = snap
        .components
        .routes
        .iter()
        .map(|(id, edge)| {
            let (from, to) = edge.endpoints();
            RouteDto {
                id: *id,
                label: edge.label().to_owned(),
                from,
                to,
                access: edge.access().into(),
                cost: edge.cost(),
                open: edge.is_open(),
            }
        })
        .collect();
    let controls = snap
        .components
        .controls
        .iter()
        .map(|(id, channel)| ChannelDto {
            id: *id,
            reach: channel.reach.clone().into(),
            controller: channel.controller,
        })
        .collect();
    let holdings = snap
        .components
        .holdings
        .iter()
        .map(|(resource, quantity)| HoldingDto {
            resource: *resource,
            quantity: *quantity,
        })
        .collect();
    let lower_office = |o: crate::OfficeSnapshot| OfficeDto {
        institution: o.institution,
        office: o.office,
        incumbent: o.incumbent,
        authority: o.authority.iter().map(AuthorityGrantViewDto::from).collect(),
    };
    Ok(ObserverSnapshotDto {
        world_id: kernel.state.header.world_id,
        revision: kernel.state.revision,
        now: kernel.state.header.now,
        state_digest: kernel.state.state_digest.clone(),
        subject_id: snap.id,
        label: snap.label,
        kind: snap.kind,
        import_key: snap.import_key,
        retired: snap.retired,
        position: snap.position,
        last_acted_at: snap.last_acted_at,
        affordances,
        routes,
        controls,
        holdings,
        dependencies: snap.dependencies.into_iter().map(Into::into).collect(),
        authority: snap
            .components
            .authority
            .iter()
            .map(AuthorityGrantViewDto::from)
            .collect(),
        offices_held: snap.offices_held.into_iter().map(lower_office).collect(),
        offices_granted: snap.offices_granted.into_iter().map(lower_office).collect(),
        redress: snap
            .redress
            .into_iter()
            .map(|r| ForumDto {
                grievance: r.grievance,
                forum: r.forum,
            })
            .collect(),
        commitments_owed_by_self: snap
            .commitments
            .into_iter()
            .map(|c| CommitmentDto {
                key: c.key,
                kind: c.kind,
                counterparty: c.counterparty,
                due: c.due,
                period: c.period,
                statement: c.statement,
                past_due: c.past_due,
            })
            .collect(),
        favors_owed_to_self: favors.into_iter().map(FavorDto::from).collect(),
        pressures: snap
            .pressures
            .into_iter()
            .map(|p| PressureDto {
                source: p.source.into(),
                magnitude: p.magnitude,
            })
            .collect(),
        knowledge: snap
            .knowledge
            .into_iter()
            .map(|k| KnowledgeDto {
                fact: k.fact,
                import_key: k.import_key,
                statement: k.statement,
                standing: match k.standing {
                    crate::FactStandingView::Claimed { by } => FactStandingViewDto::Claimed { by },
                    _ => FactStandingViewDto::Canonical,
                },
                confidence: k.confidence,
                source: k.source.into(),
                minted_at: k.minted_at,
                acquired_at: k.acquired_at,
            })
            .collect(),
    })
}

fn handle_query(kernel: &WorldKernel, req: QueryRequest) -> Result<Vec<u8>, AbiError> {
    match req {
        QueryRequest::Observer(ObserverQuery::Head) => encode_response(&head_dto(kernel)),
        QueryRequest::Observer(ObserverQuery::Knowledge { actor }) => {
            let dto = lower_observer_snapshot(kernel, actor)?;
            encode_response(&dto)
        }
        QueryRequest::System(SystemQuery::PullDeltas {
            from_revision,
            max_commits,
        }) => {
            let max_usize = max_commits as usize;
            if max_commits == 0 || max_usize > MAX_DELTA_BATCH {
                return Err(AbiError::new(
                    AlStatus::BadInput,
                    format!("max_commits must be 1..={MAX_DELTA_BATCH}, got {max_commits}"),
                ));
            }
            let total = kernel.journal.commit_count_u64();
            if from_revision > total {
                return Err(AbiError::new(
                    AlStatus::BadInput,
                    format!("from_revision {from_revision} exceeds journal length {total}"),
                ));
            }
            if let Some(cp) = kernel.journal.base_checkpoint() {
                let batch = pull_deltas_for_checkpoint(kernel, cp, from_revision, max_usize);
                return encode_response(&batch);
            }
            let (slice, has_more) = kernel.journal.commits_since(from_revision, max_usize);
            let commits: Vec<CommitDeltaDto> = slice
                .iter()
                .map(|c| lower_commit_delta(kernel, c))
                .collect();
            let next_revision = from_revision + commits.len() as u64;
            encode_response(&DeltaBatchDto {
                commits,
                next_revision,
                has_more,
            })
        }
        QueryRequest::System(SystemQuery::PullArchivedOrders {
            from_index,
            max_items,
        }) => {
            let batch = pull_archived_orders(kernel, from_index, max_items)?;
            encode_response(&batch)
        }
        QueryRequest::System(SystemQuery::SubjectsAtPlace { place }) => {
            if !kernel
                .state
                .entities
                .get(&place)
                .is_some_and(|e| e.kind == EntityKind::Place)
            {
                return Err(AbiError::new(
                    AlStatus::UnknownEntity,
                    "unknown place entity",
                ));
            }
            let subjects: Vec<SubjectId> = kernel
                .state
                .positions
                .indexed(place..=place)
                .into_iter()
                .map(|(_, subject_id)| subject_id)
                .collect();
            encode_response(&SubjectsAtPlaceDto { place, subjects })
        }
        QueryRequest::System(SystemQuery::LookupImportKey { key }) => {
            let key = key.into_import_key();
            if !key.is_canonical() {
                return Err(AbiError::new(
                    AlStatus::BadInput,
                    "import key is not canonical",
                ));
            }
            let found = kernel.state.lookup_import_key(&key).map(|owner| match owner {
                ImportKeyOwner::Subject(id) => ImportKeyTargetDto::Subject { id },
                ImportKeyOwner::Place(id) => ImportKeyTargetDto::Place { id },
                ImportKeyOwner::Fact(id) => ImportKeyTargetDto::Fact { id },
            });
            encode_response(&LookupImportKeyDto { found })
        }
        QueryRequest::System(SystemQuery::CheckGate { actor, checks }) => {
            if !kernel.state.subjects.contains_key(&actor) {
                return Err(AbiError::new(
                    AlStatus::UnknownEntity,
                    "unknown actor subject",
                ));
            }
            let bound: Vec<BoundPrecondition> =
                checks.into_iter().map(BoundPrecondition::from).collect();
            let failures: Vec<ActionMismatchDto> =
                action::preconditions_hold(&kernel.state, actor, &bound)
                    .into_iter()
                    .map(ActionMismatchDto::from)
                    .collect();
            encode_response(&GateCheckDto {
                holds: failures.is_empty(),
                failures,
            })
        }
        QueryRequest::System(SystemQuery::CheckAffordance {
            actor,
            affordance,
            bindings,
        }) => {
            if !kernel.state.subjects.contains_key(&actor) {
                return Err(AbiError::new(
                    AlStatus::UnknownEntity,
                    "unknown actor subject",
                ));
            }
            let dto = match crate::require_granted(&kernel.state, actor, affordance) {
                Ok(granted) => {
                    let raw_bindings: Vec<RoleBinding> =
                        bindings.into_iter().map(RoleBinding::from).collect();
                    let failures: Vec<ActionMismatchDto> =
                        action::check_affordance_gates(&kernel.state, actor, &granted, &raw_bindings)
                            .into_iter()
                            .map(ActionMismatchDto::from)
                            .collect();
                    AffordanceCheckDto {
                        granted: true,
                        holds: failures.is_empty(),
                        failures,
                    }
                }
                Err(KernelError::AffordanceDenied) => AffordanceCheckDto {
                    granted: false,
                    holds: false,
                    failures: Vec::new(),
                },
                Err(err) => return Err(AbiError::from(err)),
            };
            encode_response(&dto)
        }
    }
}

// ============================================================================
// 8 #[unsafe(no_mangle)] extern "C" Exports
// ============================================================================

#[unsafe(no_mangle)]
pub extern "C" fn al_abi_version() -> u32 {
    ABI_VERSION
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn al_free_buffer(buf: AlBuffer) {
    if !buf.ptr.is_null() && buf.len > 0 {
        let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
            drop(Box::from_raw(slice_from_raw_parts_mut(buf.ptr, buf.len)));
        }));
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn al_free_world(world: *mut AlWorld) {
    if !world.is_null() {
        let _ = catch_unwind(AssertUnwindSafe(|| unsafe {
            drop(Box::from_raw(world));
        }));
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn al_create(
    req_ptr: *const u8,
    req_len: usize,
    out_world: *mut *mut AlWorld,
    out_buf: *mut AlBuffer,
    out_err: *mut AlBuffer,
) -> i32 {
    unsafe {
        zero_out_buf(out_buf);
        zero_out_buf(out_err);
        if !out_world.is_null() {
            *out_world = null_mut();
        }
    }
    if out_world.is_null() || out_buf.is_null() || out_err.is_null() {
        return unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::BadInput, "required output pointer is null"),
            )
        };
    }
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<(AlWorld, Vec<u8>), AbiError> {
        let bytes = unsafe { checked_input_slice(req_ptr, req_len, MAX_FRAME_BYTES, "request") }?;
        let req: GenesisRequest = decode_request(bytes)?;
        let (create, caller) = lower_genesis_request(req)?;
        let (kernel, receipt) = WorldKernel::create(create, &caller).map_err(AbiError::from)?;
        let dto = CreationReceiptDto {
            command_id: receipt.command_id,
            world_id: receipt.world_id,
            resulting_state_digest: receipt.resulting_state_digest,
            commit_digest: receipt.commit_digest,
        };
        let buf = encode_response(&dto)?;
        Ok((
            AlWorld {
                kernel,
                poisoned: false,
                _not_sync: PhantomData,
            },
            buf,
        ))
    }));
    match result {
        Ok(Ok((world, buf))) => {
            unsafe {
                *out_world = Box::into_raw(Box::new(world));
                write_out_buf(out_buf, buf);
            }
            AlStatus::Ok as i32
        }
        Ok(Err(err)) => unsafe { write_err(out_err, err) },
        Err(_) => unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::Panic, "panic caught across al_create"),
            )
        },
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn al_open(
    journal_ptr: *const u8,
    journal_len: usize,
    meta_ptr: *const u8,
    meta_len: usize,
    out_world: *mut *mut AlWorld,
    out_buf: *mut AlBuffer,
    out_err: *mut AlBuffer,
) -> i32 {
    unsafe {
        zero_out_buf(out_buf);
        zero_out_buf(out_err);
        if !out_world.is_null() {
            *out_world = null_mut();
        }
    }
    if out_world.is_null() || out_buf.is_null() || out_err.is_null() {
        return unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::BadInput, "required output pointer is null"),
            )
        };
    }
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<(AlWorld, Vec<u8>), AbiError> {
        let journal_bytes =
            unsafe { checked_input_slice(journal_ptr, journal_len, MAX_JOURNAL_BYTES, "journal") }?;
        let meta_bytes =
            unsafe { checked_input_slice(meta_ptr, meta_len, MAX_FRAME_BYTES, "open meta") }?;
        let meta: OpenMeta = decode_request(meta_bytes)?;
        let kernel = WorldKernel::open(journal_bytes).map_err(AbiError::from)?;
        if let Some(expected) = meta.expected_head
            && (kernel.state.revision != expected.revision
                || kernel.state.state_digest != expected.state_digest)
        {
            return Err(AbiError::new(
                AlStatus::HeadMismatch,
                format!(
                    "expected head ({}, {}), got ({}, {})",
                    expected.revision,
                    expected.state_digest,
                    kernel.state.revision,
                    kernel.state.state_digest
                ),
            ));
        }
        let buf = encode_response(&head_dto(&kernel))?;
        Ok((
            AlWorld {
                kernel,
                poisoned: false,
                _not_sync: PhantomData,
            },
            buf,
        ))
    }));
    match result {
        Ok(Ok((world, buf))) => {
            unsafe {
                *out_world = Box::into_raw(Box::new(world));
                write_out_buf(out_buf, buf);
            }
            AlStatus::Ok as i32
        }
        Ok(Err(err)) => unsafe { write_err(out_err, err) },
        Err(_) => unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::Panic, "panic caught across al_open"),
            )
        },
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn al_submit(
    world: *mut AlWorld,
    req_ptr: *const u8,
    req_len: usize,
    out_buf: *mut AlBuffer,
    out_err: *mut AlBuffer,
) -> i32 {
    unsafe {
        zero_out_buf(out_buf);
        zero_out_buf(out_err);
    }
    if world.is_null() || out_buf.is_null() || out_err.is_null() {
        return unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::BadInput, "required pointer is null"),
            )
        };
    }
    let world_ref = unsafe { &mut *world };
    if world_ref.poisoned {
        return unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::Poisoned, "world handle is poisoned"),
            )
        };
    }
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<Vec<u8>, AbiError> {
        let bytes = unsafe { checked_input_slice(req_ptr, req_len, MAX_FRAME_BYTES, "request") }?;
        let req: SubmitRequest = decode_request(bytes)?;
        let body = lower_narrative_command(req.command)?;
        let envelope = CommandEnvelope {
            world_id: world_ref.kernel.state.header.world_id,
            expected_revision: req.expected_revision,
            caller: CallerId::Play,
            body,
        };
        let receipt = world_ref
            .kernel
            .submit(envelope, &AuthenticatedCaller::verified_play())
            .map_err(AbiError::from)?;
        let (event_id, order_payload_digest) = match world_ref.kernel.journal.last_commit() {
            Some(commit) => match &commit.effect {
                WorldEffect::Acted { event, .. } => {
                    (Some(event.id), event.order_payload_digest.clone())
                }
                _ => (None, None),
            },
            None => (None, None),
        };
        let dto = SubmitReceiptDto {
            command_id: receipt.command_id,
            resulting_revision: receipt.resulting_revision,
            resulting_state_digest: receipt.resulting_state_digest,
            commit_digest: receipt.commit_digest,
            event_id,
            order_payload_digest,
        };
        encode_response(&dto)
    }));
    match result {
        Ok(Ok(buf)) => {
            unsafe {
                write_out_buf(out_buf, buf);
            }
            AlStatus::Ok as i32
        }
        Ok(Err(err)) => unsafe { write_err(out_err, err) },
        Err(_) => {
            world_ref.poisoned = true;
            unsafe {
                write_err(
                    out_err,
                    AbiError::new(AlStatus::Panic, "panic caught across al_submit"),
                )
            }
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn al_export(
    world: *mut AlWorld,
    out_buf: *mut AlBuffer,
    out_err: *mut AlBuffer,
) -> i32 {
    unsafe {
        zero_out_buf(out_buf);
        zero_out_buf(out_err);
    }
    if world.is_null() || out_buf.is_null() || out_err.is_null() {
        return unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::BadInput, "required pointer is null"),
            )
        };
    }
    let world_ref = unsafe { &mut *world };
    if world_ref.poisoned {
        return unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::Poisoned, "world handle is poisoned"),
            )
        };
    }
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<Vec<u8>, AbiError> {
        let exported = world_ref.kernel.export().map_err(AbiError::from)?;
        if exported.len() > MAX_JOURNAL_BYTES {
            return Err(AbiError::new(
                AlStatus::InternalInvariant,
                format!(
                    "exported journal length {} exceeds MAX_JOURNAL_BYTES ({MAX_JOURNAL_BYTES})",
                    exported.len()
                ),
            ));
        }
        Ok(exported)
    }));
    match result {
        Ok(Ok(buf)) => {
            unsafe {
                write_out_buf(out_buf, buf);
            }
            AlStatus::Ok as i32
        }
        Ok(Err(err)) => unsafe { write_err(out_err, err) },
        Err(_) => {
            world_ref.poisoned = true;
            unsafe {
                write_err(
                    out_err,
                    AbiError::new(AlStatus::Panic, "panic caught across al_export"),
                )
            }
        }
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn al_query(
    world: *mut AlWorld,
    req_ptr: *const u8,
    req_len: usize,
    out_buf: *mut AlBuffer,
    out_err: *mut AlBuffer,
) -> i32 {
    unsafe {
        zero_out_buf(out_buf);
        zero_out_buf(out_err);
    }
    if world.is_null() || out_buf.is_null() || out_err.is_null() {
        return unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::BadInput, "required pointer is null"),
            )
        };
    }
    let world_ref = unsafe { &mut *world };
    if world_ref.poisoned {
        return unsafe {
            write_err(
                out_err,
                AbiError::new(AlStatus::Poisoned, "world handle is poisoned"),
            )
        };
    }
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<Vec<u8>, AbiError> {
        let bytes = unsafe { checked_input_slice(req_ptr, req_len, MAX_FRAME_BYTES, "query") }?;
        let req: QueryRequest = decode_request(bytes)?;
        handle_query(&world_ref.kernel, req)
    }));
    match result {
        Ok(Ok(buf)) => {
            unsafe {
                write_out_buf(out_buf, buf);
            }
            AlStatus::Ok as i32
        }
        Ok(Err(err)) => unsafe { write_err(out_err, err) },
        Err(_) => {
            world_ref.poisoned = true;
            unsafe {
                write_err(
                    out_err,
                    AbiError::new(AlStatus::Panic, "panic caught across al_query"),
                )
            }
        }
    }
}
