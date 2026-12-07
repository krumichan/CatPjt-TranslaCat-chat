using TranslaCat.Chat.Application.Ai;

namespace TranslaCat.Chat.UnitTests.Ai;

public sealed class ChatAiPolicyTests
{
    [Theory]
    [InlineData("@Mika 안녕!", "Mika", true)]
    [InlineData("@Mi도 같이", "Mi", true)]
    [InlineData("@Mikaela는 다른 이름", "Mika", false)]
    [InlineData("@mIkA hello", "Mika", true)]
    [InlineData("user@Mika.com", "Mika", false)]
    [InlineData("_@Mika", "Mika", false)]
    [InlineData("@Mika는", "Mika", true)]
    [InlineData("@Mika이랑 같이", "Mika", true)]
    [InlineData("@Mika나다", "Mika", false)]
    [InlineData("@Mika\u00a0", "Mika", false)]
    [InlineData("😀@Mika😀", "Mika", true)]
    [InlineData("𐐀@Mika", "Mika", false)]
    [InlineData("@M.i+!", "M.i+", true)]
    [InlineData(" ", "Mika", false)]
    // 닉네임의 명시적 호출과 한국어 조사는 허용하되 다른 닉네임이나 주소의 일부를 호출로 처리하지 않는지 확인한다.
    public void Mention_boundaries_preserve_explicit_names_and_known_korean_particles(string content, string nickname, bool expected)
    {
        // 준비 / 실행
        bool result = ChatAiPolicies.ContainsMention(content, nickname);

        // 검증
        Assert.Equal(expected, result);
    }

    // 높은 32비트가 있는 메시지 ID도 Java long 해시와 동일한 후보 위치를 선택하는지 확인한다.
    [Theory]
    [InlineData(1L, 3, 1)]
    [InlineData(4294967296L, 3, 1)]
    [InlineData(long.MaxValue, 3, 1)]
    public void Conversation_selection_uses_Java_long_hash_and_positive_floor_mod(long id, int count, int expected)
    {
        // 준비 / 실행
        int result = ChatAiPolicies.ConversationCandidateIndex(id, count);

        // 검증
        Assert.Equal(expected, result);
    }

    // 보조 평면 문자도 한 글자로 세고 난수 비율이 범위를 벗어나면 가까운 경계값으로 제한하는지 확인한다.
    [Theory]
    [InlineData("😀", 1, 2104)]
    [InlineData("가", 0, 1200)]
    [InlineData("가", -1, 1200)]
    [InlineData("가", 2, 2104)]
    public void Humanized_delay_counts_codepoints_and_clamps_random_ratio(string text, double ratio, int expectedMillis)
    {
        // 준비 / 실행
        var result = ChatAiPolicies.ResponseDelay(text, 1200, 3500, ratio);

        // 검증
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMillis), result);
    }

    // 긴 메시지의 지연은 최대값을 넘지 않고 0.5의 반올림은 기존 Java 결과와 같은지 확인한다.
    [Fact]
    public void Long_response_delay_remains_bounded_and_java_rounding_is_not_bankers_rounding()
    {
        // 준비
        var longText = new string('가', 800);

        // 실행
        var maximum = ChatAiPolicies.ResponseDelay(longText, 1200, 3500, 1);
        var midpoint = ChatAiPolicies.ResponseDelay("", 1200, 1201, 0.5);

        // 검증
        Assert.Equal(TimeSpan.FromMilliseconds(3500), maximum);
        Assert.Equal(TimeSpan.FromMilliseconds(1201), midpoint);
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(21, true)]
    [InlineData(22, false)]
    // 허용 구간의 시작은 포함하고 끝에서는 실행하지 않는 시간 경계를 확인한다.
    public void Revival_window_includes_start_and_excludes_end(int hour, bool expected)
    {
        // 준비
        var now = new DateTime(2026, 8, 9, hour, 0, 0);

        // 실행
        bool result = ChatAiPolicies.WithinRevivalWindow(now, TimeSpan.FromHours(10), TimeSpan.FromHours(22));

        // 검증
        Assert.Equal(expected, result);
    }

    // 다음 실행은 최소 지연을 지키고 허용된 다음 날 구간으로 이동하며 같은 입력에서 같은 시각을 얻는지 확인한다.
    [Fact]
    public void Revival_distribution_preserves_minimum_delay_and_next_allowed_day()
    {
        // 준비
        var human = new DateTime(2026, 8, 9, 23, 0, 0);
        var earliest = human.AddHours(24);

        // 실행
        var first = ChatAiPolicies.ScheduleRevival(10, 1, 1, earliest, TimeSpan.FromHours(10), TimeSpan.FromHours(22));
        var repeated = ChatAiPolicies.ScheduleRevival(10, 1, 1, earliest, TimeSpan.FromHours(10), TimeSpan.FromHours(22));

        // 검증
        Assert.Equal(human.Date.AddDays(2), first.Date);
        Assert.Equal(first, repeated);
        Assert.True(first >= earliest);
        Assert.InRange(first.TimeOfDay, TimeSpan.FromHours(10), TimeSpan.FromHours(22) - TimeSpan.FromTicks(1));
    }

    // 실패 후 재시도는 후보 시간을 다시 분산하지 않고 다음 허용 구간의 시작으로 이동하는지 확인한다.
    [Fact]
    public void Revival_retry_does_not_distribute_and_moves_to_next_window_start()
    {
        // 준비
        var failed = new DateTime(2026, 8, 9, 21, 59, 0);

        // 실행
        var retry = ChatAiPolicies.ScheduleRevivalRetry(failed, 5, TimeSpan.FromHours(10), TimeSpan.FromHours(22));

        // 검증
        Assert.Equal(new DateTime(2026, 8, 10, 10, 0, 0), retry);
    }
}
