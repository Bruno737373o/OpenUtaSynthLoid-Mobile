//! Error type and result alias shared by all freev6 modules.

use std::fmt;

/// Equivalent of the reference implementation's `InvalidDataError`.
///
/// The reference uses a single runtime-error family for invalid input,
/// malformed files and out-of-range arguments; freev6 keeps one error type so
/// call sites stay compact and error messages remain identical.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Error(pub String);

impl Error {
    pub fn new(message: impl Into<String>) -> Self {
        Self(message.into())
    }
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for Error {}

pub type Result<T> = std::result::Result<T, Error>;

/// Builds an `Err(Error)` from any displayable message.
pub fn fail<T>(message: impl Into<String>) -> Result<T> {
    Err(Error::new(message))
}
