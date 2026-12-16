//! 只读文件映射：段文件按 mmap 方式读取（打开时不整份读进内存，按页换入）。
//!
//! 不引入第三方 crate：Windows 下直接声明 `CreateFileW / GetFileSizeEx /
//! CreateFileMappingW / MapViewOfFile / UnmapViewOfFile / CloseHandle` 六个系统调用；
//! 其他平台（只可能在本机开发时跑单元测试遇到）退回整份读入的 `Vec<u8>` 实现。

use std::path::Path;

pub struct Map {
    imp: imp::Inner,
}

impl Map {
    pub fn open(path: &Path) -> Result<Map, String> {
        imp::Inner::open(path).map(|imp| Map { imp })
    }

    #[inline]
    pub fn as_slice(&self) -> &[u8] {
        self.imp.as_slice()
    }
}

#[cfg(windows)]
mod imp {
    use std::ffi::c_void;
    use std::os::windows::ffi::OsStrExt;
    use std::path::Path;

    #[link(name = "kernel32")]
    extern "system" {
        fn CreateFileW(
            lp_file_name: *const u16,
            desired_access: u32,
            share_mode: u32,
            security_attributes: *mut c_void,
            creation_disposition: u32,
            flags_and_attributes: u32,
            template_file: *mut c_void,
        ) -> *mut c_void;
        fn GetFileSizeEx(file: *mut c_void, size: *mut i64) -> i32;
        fn CreateFileMappingW(
            file: *mut c_void,
            security_attributes: *mut c_void,
            protect: u32,
            max_size_high: u32,
            max_size_low: u32,
            name: *const u16,
        ) -> *mut c_void;
        fn MapViewOfFile(
            mapping: *mut c_void,
            desired_access: u32,
            offset_high: u32,
            offset_low: u32,
            number_of_bytes_to_map: usize,
        ) -> *mut c_void;
        fn UnmapViewOfFile(base_address: *const c_void) -> i32;
        fn CloseHandle(object: *mut c_void) -> i32;
        fn GetLastError() -> u32;
    }

    const GENERIC_READ: u32 = 0x8000_0000;
    const FILE_SHARE_READ_WRITE_DELETE: u32 = 0x0000_0007;
    const OPEN_EXISTING: u32 = 3;
    const FILE_ATTRIBUTE_NORMAL: u32 = 0x80;
    const PAGE_READONLY: u32 = 0x02;
    const FILE_MAP_READ: u32 = 0x0004;
    const INVALID_HANDLE_VALUE: isize = -1;

    pub struct Inner {
        ptr: *const u8,
        len: usize,
        mapping: *mut c_void,
        file: *mut c_void,
        owned: Option<Vec<u8>>,
    }

    // 映射内存本身只读、生命周期绑定到本对象；跨线程只读访问是安全的。
    unsafe impl Send for Inner {}
    unsafe impl Sync for Inner {}

    impl Inner {
        pub fn open(path: &Path) -> Result<Inner, String> {
            let wide: Vec<u16> = path.as_os_str().encode_wide().chain(std::iter::once(0)).collect();
            unsafe {
                let file = CreateFileW(
                    wide.as_ptr(),
                    GENERIC_READ,
                    FILE_SHARE_READ_WRITE_DELETE,
                    std::ptr::null_mut(),
                    OPEN_EXISTING,
                    FILE_ATTRIBUTE_NORMAL,
                    std::ptr::null_mut(),
                );
                if file as isize == INVALID_HANDLE_VALUE {
                    return Err(format!("打开文件失败（错误码 {}）：{}", GetLastError(), path.display()));
                }
                let mut size = 0i64;
                if GetFileSizeEx(file, &mut size) == 0 {
                    let code = GetLastError();
                    CloseHandle(file);
                    return Err(format!("读取文件大小失败（错误码 {}）：{}", code, path.display()));
                }
                if size <= 0 {
                    // 空文件在 Windows 上无法建映射视图：用空切片表示。
                    return Ok(Inner { ptr: std::ptr::null(), len: 0, mapping: std::ptr::null_mut(), file, owned: None });
                }
                let mapping = CreateFileMappingW(file, std::ptr::null_mut(), PAGE_READONLY, 0, 0, std::ptr::null());
                if mapping.is_null() {
                    let code = GetLastError();
                    CloseHandle(file);
                    return Err(format!("创建文件映射失败（错误码 {}）：{}", code, path.display()));
                }
                let view = MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 0);
                if view.is_null() {
                    let code = GetLastError();
                    CloseHandle(mapping);
                    CloseHandle(file);
                    return Err(format!("映射文件视图失败（错误码 {}）：{}", code, path.display()));
                }
                Ok(Inner {
                    ptr: view as *const u8,
                    len: size as usize,
                    mapping,
                    file,
                    owned: None,
                })
            }
        }

        pub fn as_slice(&self) -> &[u8] {
            if let Some(v) = &self.owned {
                return v;
            }
            if self.ptr.is_null() || self.len == 0 {
                return &[];
            }
            unsafe { std::slice::from_raw_parts(self.ptr, self.len) }
        }
    }

    impl Drop for Inner {
        fn drop(&mut self) {
            if !self.mapping.is_null() {
                unsafe {
                    if !self.ptr.is_null() {
                        UnmapViewOfFile(self.ptr as *const c_void);
                    }
                    CloseHandle(self.mapping);
                }
            }
            if !self.file.is_null() {
                unsafe {
                    CloseHandle(self.file);
                }
            }
        }
    }

    #[allow(dead_code)]
    fn _path_type_hint(_: &Path) {}
}

#[cfg(not(windows))]
mod imp {
    use std::path::Path;

    pub struct Inner {
        data: Vec<u8>,
    }

    impl Inner {
        pub fn open(path: &Path) -> Result<Inner, String> {
            let data = std::fs::read(path).map_err(|e| format!("读取文件失败：{e}"))?;
            Ok(Inner { data })
        }

        pub fn as_slice(&self) -> &[u8] {
            &self.data
        }
    }
}
