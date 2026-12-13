//! Re-exports the tracks-rs C ABI so this cdylib exposes the same `extern "C"`
//! functions as building tracks-rs directly.
pub use tracks::ffi::*;
