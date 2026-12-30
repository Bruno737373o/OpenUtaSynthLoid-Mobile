//! Real-input FFT matching the reference split-radix implementation.
//!
//! A complex `Complex` type with explicit formulas is used instead of a crate
//! so every arithmetic operation and its grouping is identical to the C++
//! `std::complex<double>` code compiled with `-ffp-contract=off`.

use std::f64::consts::PI;
use std::ops::{Add, Mul, Sub};

use crate::error::{fail, Result};

#[derive(Clone, Copy, Debug, Default)]
pub struct Complex {
    pub re: f64,
    pub im: f64,
}

impl Complex {
    #[inline]
    pub const fn new(re: f64, im: f64) -> Self {
        Self { re, im }
    }

    #[inline]
    pub fn conj(self) -> Self {
        Self::new(self.re, -self.im)
    }

    #[inline]
    pub fn scale(self, factor: f64) -> Self {
        Self::new(self.re * factor, self.im * factor)
    }

    #[inline]
    pub fn magnitude(self) -> f64 {
        self.re.hypot(self.im)
    }
}

impl Add for Complex {
    type Output = Complex;
    #[inline]
    fn add(self, other: Complex) -> Complex {
        Complex::new(self.re + other.re, self.im + other.im)
    }
}

impl Sub for Complex {
    type Output = Complex;
    #[inline]
    fn sub(self, other: Complex) -> Complex {
        Complex::new(self.re - other.re, self.im - other.im)
    }
}

impl Mul for Complex {
    type Output = Complex;
    #[inline]
    fn mul(self, other: Complex) -> Complex {
        Complex::new(
            self.re * other.re - self.im * other.im,
            self.re * other.im + self.im * other.re,
        )
    }
}

/// `std::polar(1.0, angle)`.
#[inline]
pub fn polar(angle: f64) -> Complex {
    Complex::new(angle.cos(), angle.sin())
}

/// `std::polar(rho, angle)` with rho != 1 (unused here, kept for completeness).
#[inline]
pub fn polar_rho(rho: f64, angle: f64) -> Complex {
    Complex::new(rho * angle.cos(), rho * angle.sin())
}

pub struct RealFourierTransform {
    length: i32,
    half: i32,
    twiddles: Vec<Complex>,
    split_twiddles: Vec<Complex>,
    bit_reverse: Vec<i32>,
    work: Vec<Complex>,
}

impl RealFourierTransform {
    pub fn new(length: i32) -> Result<Self> {
        if length < 4 || (length & (length - 1)) != 0 {
            return fail("FFT length must be a power of two >= 4");
        }
        let half = length / 2;
        let mut twiddles =
            vec![Complex::default(); if half / 2 > 0 { (half / 2) as usize } else { 1 }];
        for k in 0..half / 2 {
            twiddles[k as usize] = polar(-2.0 * PI * k as f64 / half as f64);
        }
        let mut split_twiddles = vec![Complex::default(); (half + 1) as usize];
        for k in 0..=half {
            split_twiddles[k as usize] = polar(-2.0 * PI * k as f64 / length as f64);
        }
        let mut bit_reverse = vec![0i32; half as usize];
        let mut bits = 0;
        while (1 << bits) < half {
            bits += 1;
        }
        for i in 0..half {
            let mut r = 0;
            for b in 0..bits {
                if i & (1 << b) != 0 {
                    r |= 1 << (bits - 1 - b);
                }
            }
            bit_reverse[i as usize] = r;
        }
        Ok(Self {
            length,
            half,
            twiddles,
            split_twiddles,
            bit_reverse,
            work: vec![Complex::default(); half as usize],
        })
    }

    pub fn length(&self) -> i32 {
        self.length
    }

    fn transform(&mut self, inverse: bool) {
        let half = self.half;
        for i in 0..half {
            let j = self.bit_reverse[i as usize];
            if i < j {
                self.work.swap(i as usize, j as usize);
            }
        }
        let mut size = 2;
        while size <= half {
            let step = half / size;
            for start in (0..half).step_by(size as usize) {
                for k in 0..size / 2 {
                    let mut w = self.twiddles[(k * step) as usize];
                    if inverse {
                        w = w.conj();
                    }
                    let a = self.work[(start + k) as usize];
                    let b = self.work[(start + k + size / 2) as usize] * w;
                    self.work[(start + k) as usize] = a + b;
                    self.work[(start + k + size / 2) as usize] = a - b;
                }
            }
            size <<= 1;
        }
    }

    pub fn forward(&mut self, samples: &[f64], spectrum: &mut [Complex]) {
        let half = self.half;
        for i in 0..half {
            self.work[i as usize] =
                Complex::new(samples[(2 * i) as usize], samples[(2 * i + 1) as usize]);
        }
        self.transform(false);
        for k in 0..=half {
            let a = self.work[(k % half) as usize];
            let b = self.work[((half - k) % half) as usize].conj();
            let even = (a + b).scale(0.5);
            let odd = (a - b) * Complex::new(0.0, -0.5);
            spectrum[k as usize] = even + self.split_twiddles[k as usize] * odd;
        }
        spectrum[0] = Complex::new(spectrum[0].re, 0.0);
        spectrum[half as usize] = Complex::new(spectrum[half as usize].re, 0.0);
    }

    pub fn inverse(&mut self, spectrum: &[Complex], samples: &mut [f64]) {
        let half = self.half;
        for k in 0..half {
            let mut xk = spectrum[k as usize];
            let mut xm = spectrum[(half - k) as usize].conj();
            if k == 0 {
                xk = Complex::new(xk.re, 0.0);
                xm = Complex::new(spectrum[half as usize].re, 0.0).conj();
            }
            let even = (xk + xm).scale(0.5);
            let odd = (xk - xm).scale(0.5) * self.split_twiddles[k as usize].conj();
            self.work[k as usize] = even + Complex::new(0.0, 1.0) * odd;
        }
        self.transform(true);
        let scale = 1.0 / half as f64;
        for i in 0..half {
            samples[(2 * i) as usize] = self.work[i as usize].re * scale;
            samples[(2 * i + 1) as usize] = self.work[i as usize].im * scale;
        }
    }
}
