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

    // 자주 나오는 짧은 말 → 한글 (긴 것부터 맞춰 봄). 이 말과 소리만으로 된 줄도 바로 옮긴다
    static readonly (string Ja, string Ko)[] Words = new (string, string)[]
    {
        ("きもちいいです", "좋아요"), ("きもちいい", "좋아"), ("きもちい", "좋아"), ("きもちよすぎ", "너무 좋아"),
        ("いっちゃう", "가버려"), ("いっちゃいます", "가버려요"), ("いきそう", "갈 것 같아"), ("いきます", "가요"), ("いった", "갔어"), ("いく", "가"), ("いぐ", "가"), ("いきゅ", "가"),
        ("だめです", "안 돼요"), ("だめ", "안 돼"), ("もうだめ", "이제 안 돼"),
        ("すごいです", "굉장해요"), ("すごい", "굉장해"), ("しゅごい", "굉장해"),
        ("やめて", "그만해"), ("やだ", "싫어"), ("いやだ", "싫어"), ("いや", "싫어"),
        ("すきです", "좋아해요"), ("すき", "좋아해"), ("だいすき", "너무 좋아"),
        ("でちゃう", "나와버려"), ("でる", "나와"), ("いたい", "아파"), ("あつい", "뜨거워"),
        ("まって", "잠깐만"), ("ちょっと", "잠깐"), ("もっと", "더"), ("もう", "이제"),
        ("はい", "네"), ("おい", "야"), ("ほら", "자"), ("うん", "응"), ("だいじょうぶ", "괜찮아"),
        ("おまんこ", "보지"), ("ちんぽ", "자지"), ("おちんちん", "자지"), ("おく", "안쪽"),
        ("きて", "와"), ("ください", "주세요"),
    };
    static readonly (string Ja, string Ko)[] Kanji = new (string, string)[]
    {
        ("気持ち良", "きもちい"), ("気持ちい", "きもちい"), ("気持ちよ", "きもちよ"), ("好き", "すき"), ("大好き", "だいすき"), ("凄い", "すごい"),
        ("出ちゃう", "でちゃう"), ("出る", "でる"), ("痛い", "いたい"), ("熱い", "あつい"), ("待って", "まって"), ("大丈夫", "だいじょうぶ"),
        ("嫌", "いや"), ("奥", "おく"), ("来て", "きて"), ("駄目", "だめ"), ("逝く", "いく"), ("イっちゃう", "いっちゃう"),
    };

    static readonly HashSet<char> Punct = ['、', '。', '…', '・', '!', '?', '！', '？', ' ', '　', '~', '～', '-', 'ー', '゛', '゙', ',', '.', '「', '」', '♡', '♥'];

    public static bool TryConvert(string ja, out string ko)
    {
        ko = "";
        var s = ja;
        foreach (var (k, h) in Kanji) s = s.Replace(k, h);
        s = ToHiragana(s);
        var sb = new StringBuilder();
        int sounds = 0, words = 0; bool afterWord = false;   // 바로 앞이 낱말이면 っ・ん 받침을 붙이지 않음
        for (int i = 0; i < s.Length;)
        {
            char c = s[i];
            if (c == 'っ' && afterWord) { i++; continue; }
            if (c == 'っ')   // 앞 글자에 받침 ㅅ (あっ→앗), んっ→읏, ちゅっ→츄, 맨 앞이면 무시
            {
                if (sb.Length > 0)
                {
                    if (sb[^1] == '응') sb[^1] = '읏';
                    else if (sb[^1] != '츄' && sb[^1] != '우') AddBatchim(sb, 19);
                }
                i++; continue;
            }
            if (c == 'ん' && !afterWord && sb.Length > 0 && sb[^1] is >= '가' and <= '힣' && sb[^1] != '응' && AddBatchim(sb, 21))   // あん→앙, はん→항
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
            foreach (var (wj, wk) in Words)
                if (string.CompareOrdinal(s, i, wj, 0, wj.Length) == 0)
                {
                    if (sb.Length > 0 && sb[^1] is >= '가' and <= '힣') sb.Append(", ");   // 가가가 → 가, 가, 가
                    hit = wk; i += wj.Length; words++; break;
                }
            if (hit != null) { sb.Append(hit); sounds++; afterWord = true; continue; }
            foreach (int len in new[] { 3, 2, 1 })
                if (i + len <= s.Length && Map.TryGetValue(s.Substring(i, len), out var h)) { hit = h; i += len; break; }
            if (hit == null) return false;   // 뜻 있는 말일 수 있으니 번역 AI 로
            sb.Append(hit); sounds++; afterWord = false;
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
