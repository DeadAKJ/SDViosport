use std::fs::File;
use std::io;
use std::path::Path;

/// Read-only file mapping backed by POSIX `mmap(PROT_READ, MAP_PRIVATE)` on Unix/iOS
/// and an owned buffer fallback on Windows for local unit testing.
pub struct MappedReadOnlyFile {
    #[cfg(unix)]
    ptr: *mut libc::c_void,
    #[cfg(unix)]
    len: usize,
    #[cfg(not(unix))]
    data: Vec<u8>,
}

unsafe impl Send for MappedReadOnlyFile {}
unsafe impl Sync for MappedReadOnlyFile {}

impl MappedReadOnlyFile {
    pub fn open(path: &Path) -> io::Result<Self> {
        #[cfg(unix)]
        {
            use std::os::unix::io::AsRawFd;
            let file = File::open(path)?;
            let meta = file.metadata()?;
            let len = usize::try_from(meta.len())
                .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "file too large for address space"))?;
            if len == 0 {
                return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "empty file"));
            }
            let ptr = unsafe {
                libc::mmap(
                    std::ptr::null_mut(),
                    len,
                    libc::PROT_READ,
                    libc::MAP_PRIVATE,
                    file.as_raw_fd(),
                    0,
                )
            };
            if ptr == libc::MAP_FAILED || ptr.is_null() {
                return Err(io::Error::last_os_error());
            }
            Ok(Self { ptr, len })
        }

        #[cfg(not(unix))]
        {
            use std::io::Read;
            let mut file = File::open(path)?;
            let mut data = Vec::new();
            file.read_to_end(&mut data)?;
            if data.is_empty() {
                return Err(io::Error::new(io::ErrorKind::UnexpectedEof, "empty file"));
            }
            Ok(Self { data })
        }
    }

    #[inline]
    pub fn as_slice(&self) -> &[u8] {
        #[cfg(unix)]
        unsafe {
            std::slice::from_raw_parts(self.ptr as *const u8, self.len)
        }
        #[cfg(not(unix))]
        {
            &self.data
        }
    }

    #[inline]
    pub fn as_ptr(&self) -> *const u8 {
        #[cfg(unix)]
        {
            self.ptr as *const u8
        }
        #[cfg(not(unix))]
        {
            self.data.as_ptr()
        }
    }

    #[inline]
    pub fn len(&self) -> usize {
        #[cfg(unix)]
        {
            self.len
        }
        #[cfg(not(unix))]
        {
            self.data.len()
        }
    }
}

#[cfg(unix)]
impl Drop for MappedReadOnlyFile {
    fn drop(&mut self) {
        if !self.ptr.is_null() && self.ptr != libc::MAP_FAILED && self.len > 0 {
            unsafe {
                libc::munmap(self.ptr, self.len);
            }
        }
    }
}
