//! The generator behind `new System.Random(seed)`. The demo mailbox must look the same as in the .NET application, and
//! message sizes and identifiers depend on the exact sequence. Not for security.

pub struct NetRandom {
    state: [i32; 56],
    next: usize,
    other: usize,
}

impl NetRandom {
    pub fn new(seed: i32) -> Self {
        let mut state = [0i32; 56];
        let mut mj = 161_803_398i32.wrapping_sub(seed.checked_abs().unwrap_or(i32::MAX));
        state[55] = mj;
        let mut mk = 1i32;
        let mut index = 0;
        for _ in 1..55 {
            index = (index + 21) % 55;
            state[index] = mk;
            mk = mj.wrapping_sub(mk);
            if mk < 0 {
                mk = mk.wrapping_add(i32::MAX);
            }
            mj = state[index];
        }
        for _ in 0..4 {
            for i in 1..56 {
                let n = if i + 30 >= 55 { i + 30 - 55 } else { i + 30 };
                state[i] = state[i].wrapping_sub(state[1 + n]);
                if state[i] < 0 {
                    state[i] = state[i].wrapping_add(i32::MAX);
                }
            }
        }
        Self { state, next: 0, other: 21 }
    }

    fn sample(&mut self) -> i32 {
        let step = |i: usize| if i + 1 >= 56 { 1 } else { i + 1 };
        self.next = step(self.next);
        self.other = step(self.other);
        let mut value = self.state[self.next].wrapping_sub(self.state[self.other]);
        if value == i32::MAX {
            value -= 1;
        }
        if value < 0 {
            value = value.wrapping_add(i32::MAX);
        }
        self.state[self.next] = value;
        value
    }

    /// 0 (inclusive) to 1 (exclusive).
    pub fn next_double(&mut self) -> f64 {
        f64::from(self.sample()) * (1.0 / f64::from(i32::MAX))
    }

    /// 0 (inclusive) to `max` (exclusive).
    pub fn below(&mut self, max: usize) -> usize {
        (self.next_double() * max as f64) as usize
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn known_sequence() {
        // Well-known first values of `new Random(42)`: Next() = 1434747710, 302596119, 269548474.
        let mut random = NetRandom::new(42);
        assert_eq!([random.sample(), random.sample(), random.sample()], [1_434_747_710, 302_596_119, 269_548_474]);
    }
}
