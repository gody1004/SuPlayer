using System.Collections.Generic;
using System.Text;

namespace Flyleaf.SuAi;

/// <summary>
/// 신음·숨소리·효과음만으로 된 줄(はぁ、はぁ / んっ! / ちゅ…)은 번역 AI를 거치지 않고 한글 소리로 바로 옮긴다.
/// 이런 줄이 절반 넘게 나와서, 번역 AI는 진짜 대사에만 쓰게 하려는 것.
/// "いく", "やめ", "ください" 처럼 뜻이 있는 말은 여기 글자로만 이뤄지지 않아서 걸러진다.
/// </summary>
public static class Interjection
{
    // 소리 글자 → 한글 (히라가나 기준, 가타카나는 바꿔서 봄)
    static readonly Dictionary<string, string> Map = new()
    {
        ["あ"] = "아", ["い"] = "이", ["う"] = "우", ["え"] = "에", ["お"] = "오",
        ["ぁ"] = "아", ["ぃ"] = "이", ["ぅ"] = "우", ["ぇ"] = "에", ["ぉ"] = "오",
        ["は"] = "하", ["ひ"] = "히", ["ふ"] = "후", ["へ"] = "헤", ["ほ"] = "호",
        ["ひゃ"] = "햐", ["ひゅ"] = "휴", ["ひょ"] = "효",
        ["ん"] = "응", ["む"] = "무", ["ぐ"] = "그", ["ちゅ"] = "츄", ["ちゅう"] = "츄우",
        ["れ"] = "레", ["ろ"] = "로", ["ぱ"] = "파", ["ぷ"] = "푸", ["ぺ"] = "페", ["ぽ"] = "포",
    };

    static readonly HashSet<char> Punct = ['、', '。', '…', '・', '!', '?', '！', '？', ' ', '　', '~', '～', '-', 'ー', '゛', '゙', ',', '.', '「', '」', '♡', '♥'];

    public static bool TryConvert(string ja, out string ko)
    {
        ko = "";
        var s = ToHiragana(ja);
        var sb = new StringBuilder();
        int sounds = 0;
        for (int i = 0; i < s.Length;)
        {
            char c = s[i];
            if (c == 'っ')   // 앞 글자에 받침 ㅅ (あっ→앗), んっ→읏, ちゅっ→츄, 맨 앞이면 무시
            {
                if (sb.Length > 0)
                {
                    if (sb[^1] == '응') sb[^1] = '읏';
                    else if (sb[^1] != '츄' && sb[^1] != '우') AddBatchim(sb, 19);
                }
                i++; continue;
            }
            if (c == 'ん' && sb.Length > 0 && sb[^1] is >= '가' and <= '힣' && sb[^1] != '응' && AddBatchim(sb, 21))   // あん→앙, はん→항
            {
                sounds++; i++; continue;
            }
            if (Punct.Contains(c))
            {
                sb.Append(c switch { 'ー' or '～' or '~' => '-', '゛' or '゙' => '\0', '、' => ',', '。' => '.', '！' => '!', '？' => '?', '　' => ' ', _ => c });
                if (sb.Length > 0 && sb[^1] == '\0') sb.Length--;
                i++; continue;
            }
            string? hit = null;
            foreach (int len in new[] { 3, 2, 1 })
                if (i + len <= s.Length && Map.TryGetValue(s.Substring(i, len), out var h)) { hit = h; i += len; break; }
            if (hit == null) return false;   // 뜻 있는 말일 수 있으니 번역 AI 로
            sb.Append(hit); sounds++;
        }
        if (sounds == 0) return false;
        ko = sb.ToString().Replace(", ", ",").Replace(",", ", ").Trim();
        // "응응" 처럼 같은 소리만 이어지면 "응…" 처럼 자연스럽게
        ko = ko.Replace("응응응", "음…").Replace("응응", "으음");
        return true;
    }

    /// <summary>마지막 한글 글자에 받침을 붙인다 (19 = ㅅ, 21 = ㅇ). 받침이 이미 있으면 그대로</summary>
    static bool AddBatchim(StringBuilder sb, int jong)
    {
        char last = sb[^1];
        if (last < 0xAC00 || last > 0xD7A3) return false;
        if ((last - 0xAC00) % 28 != 0) return false;
        sb[^1] = (char)(last + jong);
        return true;
    }

    static string ToHiragana(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c);
        return sb.ToString();
    }
}
