using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TranslaCat.Chat.Application.Messaging;

namespace TranslaCat.Chat.Application.Ai;

public static class ChatAiPolicies
{
    private static readonly string[] KoreanParticles = ["은", "는", "이", "가", "을", "를", "도", "만", "와", "과", "랑", "이랑", "의", "에", "에서", "에게", "한테", "께", "께서", "으로", "로", "부터", "까지", "처럼", "보다", "하고"];

    /// <summary>
    /// 유효한 닉네임의 멘션이 메시지에 하나라도 있는지 확인한다.
    /// 앞 문자가 이메일 또는 다른 이름의 일부거나, 뒤가 기존 한국어 조사 및 허용 구분자 경계에 맞지 않으면 해당 일치는 건너뛴다.
    /// </summary>
    public static bool ContainsMention(string? content, string? nickname)
    {
        if (content is null
            || ChatMessageText.IsBlank(content)
            || nickname is null
            || ChatMessageText.IsBlank(nickname))
        {
            return false;
        }

        // 부분 닉네임과 이메일을 제외하면서 원본이 열거한 한국어 조사만 추가 경계로 인정한다.
        string expression = "@" + Regex.Escape(ChatMessageText.Trim(nickname));
        foreach (Match match in Regex.Matches(content, expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1)))
        {
            if (match.Index > 0)
            {
                Rune.DecodeLastFromUtf16(content.AsSpan(0, match.Index), out var previous, out _);
                if (Rune.IsLetterOrDigit(previous) || previous.Value == '_' || Rune.GetUnicodeCategory(previous)
                    is UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber)
                {
                    continue;
                }
            }

            // 앞쪽의 단어 경계를 이미 확인한 경우에만 이름 뒤나 조사 뒤가 실제 멘션 경계인지 판단한다.
            int end = match.Index + match.Length;
            if (MentionBoundary(content, end) || KoreanParticles.Any(particle =>
                content.AsSpan(end).StartsWith(particle, StringComparison.Ordinal)
                && MentionBoundary(content, end + particle.Length)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 메시지 ID의 Java Long 해시로 후보 인덱스를 결정한다. 후보가 하나 이상이어야 하며 결과는 0부터 후보 수 미만이다.
    /// </summary>
    public static int ConversationCandidateIndex(long messageId, int candidateCount)
    {
        if (candidateCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(candidateCount));
        }

        int hash = unchecked((int)(messageId ^ (long)((ulong)messageId >> 32)));
        return (int)FloorMod(hash, candidateCount);
    }

    /// <summary>
    /// 응답의 유니코드 문자 수와 입력 난수 비율로 밀리초 대기 시간을 구한다.
    /// 최대값이 최소값 이하이면 최소값을 그대로 반환한다. 유효한 범위의 난수 비율은 0~1로 제한한다.
    /// </summary>
    public static TimeSpan ResponseDelay(string? reply, int minimumMillis, int maximumMillis, double randomRatio)
    {
        // Java codePointCount와 Math.round의 양수 규칙을 보존하며 임의 모델/발화 빈도는 바꾸지 않는다.
        long minimum = minimumMillis;
        if (maximumMillis <= minimum)
        {
            return TimeSpan.FromMilliseconds(minimum);
        }

        // 확정된 지연 범위에만 발화 길이와 난수 비율을 적용해 최소값보다 일찍 예약하지 않게 한다.
        long count = reply?.EnumerateRunes().Count() ?? 0;
        long upper = Math.Min(maximumMillis, minimum + 900 + (count * 4));
        double boundedRatio = Math.Clamp(randomRatio, 0, 1);
        return TimeSpan.FromMilliseconds(minimum + (long)Math.Floor(((upper - minimum) * boundedRatio) + 0.5));
    }

    public static bool WithinRevivalWindow(DateTime value, TimeSpan start, TimeSpan end)
    {
        ValidateWindow(start, end);
        return value.TimeOfDay >= start && value.TimeOfDay < end;
    }

    /// <summary>
    /// 가장 빠른 허용 시각 이후로 해당 일자의 허용 시간 안에 재활성 일정을 결정한다.
    /// 방·사이클·단계와 날짜의 해시를 사용해 같은 조건에서 같은 시각을 반환한다. 오늘 시간이 끝났으면 다음 날에서 선택한다.
    /// </summary>
    /// <exception cref="ArgumentException">시작과 끝이 같은 날의 유효한 범위를 이루지 못한 경우.</exception>
    public static DateTime ScheduleRevival(long roomId, long cycleVersion, int stage,
        DateTime earliest, TimeSpan start, TimeSpan end)
    {
        ValidateWindow(start, end);

        // 오늘 남은 시간부터 확인하고, 이미 끝났다면 다음 날의 전체 범위를 사용해 허용 시간 밖의 후보를 만들지 않는다.
        var date = earliest.Date;
        var windowStart = date + start;
        var windowEnd = date + end;
        if (earliest >= windowEnd)
        {
            date = date.AddDays(1);
            windowStart = date + start;
            windowEnd = date + end;
        }
        else if (earliest > windowStart)
        {
            windowStart = earliest;
        }

        // 오늘의 실제 시작·끝이 정해진 뒤 초 단위 여유를 계산한다. 후보가 사실상 하나면 바로 시작 시각을 쓴다.
        long availableSeconds = (windowEnd - windowStart).Ticks / TimeSpan.TicksPerSecond;
        if (availableSeconds <= 1)
        {
            return windowStart;
        }

        // Java Objects.hash(Long, Long, Integer, Long)와 signed floorMod 분산을 그대로 계산한다.
        long epochDay = (date - new DateTime(1970, 1, 1)).Days;
        int seed = 1;
        seed = unchecked((31 * seed) + LongHash(roomId));
        seed = unchecked((31 * seed) + LongHash(cycleVersion));
        seed = unchecked((31 * seed) + stage);
        seed = unchecked((31 * seed) + LongHash(epochDay));
        ulong mixed = unchecked((ulong)(long)seed + 0x9E3779B97F4A7C15UL);
        mixed = unchecked((mixed ^ (mixed >> 30)) * 0xBF58476D1CE4E5B9UL);
        mixed = unchecked((mixed ^ (mixed >> 27)) * 0x94D049BB133111EBUL);
        long result = unchecked((long)(mixed ^ (mixed >> 31)));
        return windowStart.AddSeconds(FloorMod(result, availableSeconds));
    }

    /// <summary>
    /// 실패 시각에 최소 1분의 지연을 더하고, 해당 시각이 허용 구간 밖이면 다음으로 열리는 시작 시각을 반환한다.
    /// </summary>
    public static DateTime ScheduleRevivalRetry(DateTime failedAt, int delayMinutes, TimeSpan start, TimeSpan end)
    {
        ValidateWindow(start, end);
        var earliest = failedAt.AddMinutes(Math.Max(1, delayMinutes));

        // 지연을 먼저 적용한 뒤 그 결과가 속한 날짜를 기준으로 다음 호출 가능 시각을 보정한다.
        if (earliest.TimeOfDay < start)
        {
            return earliest.Date + start;
        }

        return earliest.TimeOfDay >= end ? earliest.Date.AddDays(1) + start : earliest;
    }

    private static int LongHash(long value)
    {
        return unchecked((int)(value ^ (long)((ulong)value >> 32)));
    }

    private static long FloorMod(long value, long divisor)
    {
        return ((value % divisor) + divisor) % divisor;
    }

    private static void ValidateWindow(TimeSpan start, TimeSpan end)
    {
        if (start < TimeSpan.Zero || end >= TimeSpan.FromDays(1) || start >= end)
        {
            throw new ArgumentException("REVIVAL 허용 시작 시간은 종료 시간보다 빨라야 합니다.");
        }
    }

    // 이름과 한국어 조사의 끝에 사용할 허용 구분자를 확인한다. Java 모드와 같이 ASCII 공백만 허용하되 구두점·기호도 경계로 인정한다.
    private static bool MentionBoundary(string value, int index)
    {
        if (index == value.Length)
        {
            return true;
        }

        // Java (?iu)의 \s는 ASCII 공백이다. Unicode separator를 임의 멘션 경계로 넓히지 않는다.
        Rune.TryGetRuneAt(value, index, out var rune);
        return rune.Value is ' ' or '\t' or '\n' or '\v' or '\f' or '\r'
            || Rune.GetUnicodeCategory(rune) is UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation
                or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation
                or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation or UnicodeCategory.MathSymbol
                or UnicodeCategory.CurrencySymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol;
    }
}
