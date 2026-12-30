//! Parallel helpers built on std::thread::scope (zero external dependencies).

/// Maps independent indices to results in parallel, preserving order.
pub fn parallel_map<T, F>(count: usize, f: F) -> Vec<T>
where
    T: Send,
    F: Fn(usize) -> T + Sync,
{
    if count <= 1 {
        return (0..count).map(f).collect();
    }
    let threads = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1)
        .min(count)
        .min(8);
    if threads <= 1 {
        return (0..count).map(f).collect();
    }
    let chunk = (count + threads - 1) / threads;
    let f_ref = &f;
    let mut parts: Vec<Vec<T>> = std::thread::scope(|scope| {
        let mut handles = Vec::with_capacity(threads);
        let mut start = 0usize;
        while start < count {
            let end = (start + chunk).min(count);
            handles.push(scope.spawn(move || {
                let mut local = Vec::with_capacity(end - start);
                for i in start..end {
                    local.push(f_ref(i));
                }
                local
            }));
            start = end;
        }
        handles.into_iter().map(|h| h.join().unwrap()).collect()
    });
    let mut out = Vec::with_capacity(count);
    for mut p in parts.drain(..) {
        out.append(&mut p);
    }
    out
}

/// Runs `f(index, row)` over mutable rows in parallel.
pub fn parallel_for_rows<T, F>(rows: &mut [T], f: F)
where
    T: Send,
    F: Fn(usize, &mut T) + Sync,
{
    let count = rows.len();
    if count <= 1 {
        for (i, r) in rows.iter_mut().enumerate() {
            f(i, r);
        }
        return;
    }
    let threads = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1)
        .min(count)
        .min(8);
    if threads <= 1 {
        for (i, r) in rows.iter_mut().enumerate() {
            f(i, r);
        }
        return;
    }
    let chunk = (count + threads - 1) / threads;
    let f_ref = &f;
    std::thread::scope(|scope| {
        let mut offset = 0usize;
        for slice in rows.chunks_mut(chunk) {
            let base = offset;
            offset += slice.len();
            scope.spawn(move || {
                for (i, row) in slice.iter_mut().enumerate() {
                    f_ref(base + i, row);
                }
            });
        }
    });
}

/// Runs `f(chunk_index, chunk)` over fixed-size mutable chunks in parallel.
pub fn parallel_for_chunks_mut<T, F>(data: &mut [T], chunk_width: usize, f: F)
where
    T: Send,
    F: Fn(usize, &mut [T]) + Sync,
{
    if chunk_width == 0 || data.is_empty() {
        return;
    }
    let count = data.len() / chunk_width;
    if count <= 1 {
        for (i, row) in data.chunks_mut(chunk_width).enumerate() {
            f(i, row);
        }
        return;
    }
    let threads = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1)
        .min(count)
        .min(8);
    if threads <= 1 {
        for (i, row) in data.chunks_mut(chunk_width).enumerate() {
            f(i, row);
        }
        return;
    }
    let rows_per_thread = (count + threads - 1) / threads;
    let elems_per_thread = rows_per_thread * chunk_width;
    let f_ref = &f;
    std::thread::scope(|scope| {
        let mut row_base = 0usize;
        for slice in data.chunks_mut(elems_per_thread) {
            let base = row_base;
            let n_rows = slice.len() / chunk_width;
            row_base += n_rows;
            scope.spawn(move || {
                for (i, row) in slice.chunks_mut(chunk_width).enumerate() {
                    f_ref(base + i, row);
                }
            });
        }
    });
}
