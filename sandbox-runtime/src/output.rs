//! A stream's output, capped the way the in-process runner caps it (`CappedOutput.cs`, kept in step
//! by hand): its first and its last bytes, `cap` of them together, and between them a line saying how
//! many were left out — a build says what went wrong at its end. No character is split, and the whole
//! stream is drained, so a chatty command cannot block on a full pipe.

use std::collections::VecDeque;

pub struct CappedOutput {
    head_cap: usize,
    tail_cap: usize,
    head: Vec<u8>,
    tail: VecDeque<u8>,
    written: usize,
}

impl CappedOutput {
    pub fn new(cap: usize) -> Self {
        let head_cap = cap / 2;
        Self { head_cap, tail_cap: cap - head_cap, head: Vec::new(), tail: VecDeque::new(), written: 0 }
    }

    pub fn push(&mut self, chunk: &[u8]) {
        self.written += chunk.len();
        let (head, rest) = chunk.split_at(chunk.len().min(self.head_cap - self.head.len()));
        self.head.extend_from_slice(head);
        // Only the last of a chunk longer than the end's share can be part of the end.
        let last = &rest[rest.len().saturating_sub(self.tail_cap)..];
        self.tail.drain(..(self.tail.len() + last.len()).saturating_sub(self.tail_cap));
        self.tail.extend(last);
    }

    pub fn truncated(&self) -> bool {
        self.written > self.head.len() + self.tail.len()
    }

    /// The text. A character a cut falls inside is left out whole rather than mangled; invalid UTF-8
    /// the command itself wrote is replaced, as reading it into a .NET string would.
    pub fn into_text(self) -> String {
        let truncated = self.truncated();
        let Self { mut head, tail, written, .. } = self;
        let tail = Vec::from(tail);
        if !truncated {
            head.extend(tail);
            return String::from_utf8_lossy(&head).into_owned();
        }

        let head = &head[..boundary(&head)];
        let tail = &tail[tail.iter().take(3).take_while(|&&b| continues(b)).count()..];
        format!(
            "{}\n[{} bytes left out here]\n{}",
            String::from_utf8_lossy(head),
            written - head.len() - tail.len(),
            String::from_utf8_lossy(tail)
        )
    }
}

fn continues(byte: u8) -> bool {
    byte & 0b1100_0000 == 0b1000_0000
}

// The longest prefix that does not end inside a multi-byte character.
fn boundary(bytes: &[u8]) -> usize {
    let tail_start = bytes.len().saturating_sub(3);
    (tail_start..bytes.len())
        .rev()
        .find(|&i| !continues(bytes[i]))
        .filter(|&lead| {
            let width = match bytes[lead] {
                b if b < 0x80 => 1,
                b if b >= 0xF0 => 4,
                b if b >= 0xE0 => 3,
                b if b >= 0xC0 => 2,
                _ => 1,
            };
            lead + width > bytes.len()
        })
        .unwrap_or(bytes.len())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn over_the_cap_the_start_and_the_end_are_kept_with_what_was_left_out_between() {
        let mut out = CappedOutput::new(8);
        out.push(b"star");
        out.push(b"t of a long build, the failure at its ");
        out.push(b"end!");

        assert!(out.truncated());
        assert_eq!(out.into_text(), "star\n[38 bytes left out here]\nend!");
    }

    #[test]
    fn a_chunk_longer_than_the_whole_cap_keeps_its_own_start_and_end() {
        let mut out = CappedOutput::new(4);
        out.push(b"first and last");

        assert!(out.truncated());
        assert_eq!(out.into_text(), "fi\n[10 bytes left out here]\nst");
    }

    #[test]
    fn a_character_either_cut_falls_inside_is_left_out_whole() {
        let mut out = CappedOutput::new(6);
        out.push("abñ--ñyz".as_bytes()); // the start's cut falls in the first ñ, the end's in the second

        assert!(out.truncated());
        assert_eq!(out.into_text(), "ab\n[6 bytes left out here]\nyz");
    }

    #[test]
    fn exactly_at_the_cap_is_not_truncated() {
        let mut out = CappedOutput::new(6);
        out.push("abñ".as_bytes()); // the start's share ends inside the ñ, and nothing was left out
        out.push(b"cd");

        assert!(!out.truncated());
        assert_eq!(out.into_text(), "abñcd");
    }
}
