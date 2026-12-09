namespace dfcompiler;

// Root.Hash (stdlib 8) and Root.Conversion.Base64 (stdlib 9.1): classes written in Dflat, added to the program when it mentions Hash or
// Base64 (AddPrelude); Root.Hash.sha1 is sent to Hash.sha1 and Root.Conversion.Base64.encode to Base64.encode (LibraryStaticPath).
public sealed partial class CodeGen {
  const string HashPrelude = """
public class Hash {
  public static fun ->arr<u8> sha1(arr<u8> data, u64 start = 0, u64 length = 18446744073709551615ul) {
    if start > data.len then throw InvalidBufferRangeException("start is past the end of the array")
    u64 count = length
    if length == 18446744073709551615ul then count = data.len - start
    if count > data.len - start then throw InvalidBufferRangeException("start and length are outside the array")
    u32 h0 = 1732584193u
    u32 h1 = 4023233417u
    u32 h2 = 2562383102u
    u32 h3 = 271733878u
    u32 h4 = 3285377520u
    u64 bits = count * 8
    u64 padded = ((count + 8) / 64 + 1) * 64
    arr<u32> w = arr<u32>[80]
    u64 pos = 0
    while pos < padded {
      u64 t = 0
      while t < 16 {
        u32 word = 0
        u64 b = 0
        while b < 4 {
          u64 k = pos + t * 4 + b
          u32 v = 0
          if k < count {
            v = (u32)data[start + k]
          } else if k == count {
            v = 128u
          } else if k >= padded - 8 {
            v = (u32)((bits >> ((padded - 1 - k) * 8)) & 255ul)
          }
          word = (word << 8) | v
          b++
        }
        w[t] = word
        t++
      }
      while t < 80 {
        u32 x = w[t - 3] ^ w[t - 8] ^ w[t - 14] ^ w[t - 16]
        w[t] = (x << 1) | (x >> 31)
        t++
      }
      u32 a = h0
      u32 bb = h1
      u32 c = h2
      u32 d = h3
      u32 e = h4
      t = 0
      while t < 80 {
        u32 f = 0
        u32 kk = 0
        if t < 20 {
          f = (bb & c) | (~bb & d)
          kk = 1518500249u
        } else if t < 40 {
          f = bb ^ c ^ d
          kk = 1859775393u
        } else if t < 60 {
          f = (bb & c) | (bb & d) | (c & d)
          kk = 2400959708u
        } else {
          f = bb ^ c ^ d
          kk = 3395469782u
        }
        u32 temp = ((a << 5) | (a >> 27)) + f + e + kk + w[t]
        e = d
        d = c
        c = (bb << 30) | (bb >> 2)
        bb = a
        a = temp
        t++
      }
      h0 = h0 + a
      h1 = h1 + bb
      h2 = h2 + c
      h3 = h3 + d
      h4 = h4 + e
      pos += 64
    }
    arr<u8> digest = arr<u8>[20]
    arr<u32> h = [h0, h1, h2, h3, h4]
    u64 i = 0
    while i < 5 {
      digest[i * 4] = (u8)(h[i] >> 24)
      digest[i * 4 + 1] = (u8)((h[i] >> 16) & 255u)
      digest[i * 4 + 2] = (u8)((h[i] >> 8) & 255u)
      digest[i * 4 + 3] = (u8)(h[i] & 255u)
      i++
    }
    return digest
  }

  public static fun ->arr<u8> sha1(string text) {
    arr<u8> bytes = text.toCStr()
    return Hash.sha1(bytes, 0, bytes.len - 1)
  }
}
""";

  const string Base64Prelude = """
public class Base64 {
  public static fun ->string encode(arr<u8> data, bool urlSafe = false) {
    string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    if urlSafe then alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"
    string text = ""
    u64 i = 0
    while i + 2 < data.len {
      u32 n = ((u32)data[i] << 16) | ((u32)data[i + 1] << 8) | (u32)data[i + 2]
      text += alphabet[(u64)((n >> 18) & 63u)]
      text += alphabet[(u64)((n >> 12) & 63u)]
      text += alphabet[(u64)((n >> 6) & 63u)]
      text += alphabet[(u64)(n & 63u)]
      i += 3
    }
    u64 rest = data.len - i
    if rest == 1 {
      u32 n = (u32)data[i] << 16
      text += alphabet[(u64)((n >> 18) & 63u)]
      text += alphabet[(u64)((n >> 12) & 63u)]
      text += "=="
    } else if rest == 2 {
      u32 n = ((u32)data[i] << 16) | ((u32)data[i + 1] << 8)
      text += alphabet[(u64)((n >> 18) & 63u)]
      text += alphabet[(u64)((n >> 12) & 63u)]
      text += alphabet[(u64)((n >> 6) & 63u)]
      text += "="
    }
    return text
  }

  public static fun ->arr<u8> decode(string text) {
    arr<u8> chars = text.toCStr()
    u64 n = chars.len - 1
    u64 end = n
    if end > 0 && chars[end - 1] == 61 then end--
    if end > 0 && chars[end - 1] == 61 then end--
    if end != n && n % 4 != 0 then return null
    if end % 4 == 1 then return null
    u64 size = end / 4 * 3
    if end % 4 == 2 then size += 1
    if end % 4 == 3 then size += 2
    arr<u8> bytes = arr<u8>[size]
    u32 acc = 0
    u32 held = 0
    u64 out = 0
    u64 i = 0
    while i < end {
      u32 c = (u32)chars[i]
      u32 v = 64u
      if c >= 65u && c <= 90u {
        v = c - 65u
      } else if c >= 97u && c <= 122u {
        v = c - 71u
      } else if c >= 48u && c <= 57u {
        v = c + 4u
      } else if c == 43u || c == 45u {
        v = 62u
      } else if c == 47u || c == 95u {
        v = 63u
      }
      if v == 64u then return null
      acc = (acc << 6) | v
      held += 6
      if held >= 8 {
        held -= 8
        bytes[out] = (u8)((acc >> held) & 255u)
        out++
      }
      i++
    }
    return bytes
  }
}
""";
}
