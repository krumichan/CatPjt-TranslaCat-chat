using System.Globalization;

namespace TranslaCat.Chat.Application.Messaging;

public static class ChatMessageText
{
    /// <summary>기존 Java String.trim 규칙에 따라 문자열 양끝에서 U+0020 이하를 제거한다.</summary>
    public static string Trim(string value)
    {
        int first = 0;
        int last = value.Length - 1;
        while (first <= last && value[first] <= '\u0020')
        {
            first++;
        }

        // 시작을 먼저 찾고 끝이 시작보다 앞서면 정지해 빈 문자열도 올바른 범위로 돌려준다.
        while (last >= first && value[last] <= '\u0020')
        {
            last--;
        }

        return value.Substring(first, last - first + 1);
    }

    /// <summary>기존 Java String.isBlank 판정으로 null 또는 모든 코드 단위가 해당 공백이면 true를 반환한다.</summary>
    public static bool IsBlank(string? value)
    {
        if (value is null)
        {
            return true;
        }

        // 줄바꿈 없는 세 공백은 Unicode 구분 범주에 속해도 이 계약에서 빈 문자열로 간주하지 않는다.
        return value.All(character => character is (>= '\u0009' and <= '\u000d')
            or (>= '\u001c' and <= '\u001f')
            || (character is not ('\u00a0' or '\u2007' or '\u202f')
                && char.GetUnicodeCategory(character) is UnicodeCategory.SpaceSeparator
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator));
    }
}
