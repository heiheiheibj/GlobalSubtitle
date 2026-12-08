using GlobalSubtitle.Core.Translation;

namespace GlobalSubtitle.Tests;

public class FakeTranslator : ITranslator
{
    public int CallCount;
    public List<(string Text, bool IsPartial)> Calls { get; } = new();
    public Func<string, bool, string> Translate { get; set; } = (text, isPartial) => $"[中]{text}";
    public int DelayMs { get; set; } = 0;

    public Task<string> TranslateAsync(string sourceText, bool isPartial, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref CallCount);
        Calls.Add((sourceText, isPartial));
        if (DelayMs > 0)
            Thread.Sleep(DelayMs);
        return Task.FromResult(Translate(sourceText, isPartial));
    }
}

public class TranslationWorkerTests
{
    private static TranslationWorker Create(FakeTranslator translator, Func<long>? generation = null) =>
        new(translator, generation ?? (() => 1), finalCapacity: 3);

    [Fact]
    public async Task DifferentSentences_Final_NotOverwritten_AllDelivered()
    {
        var translator = new FakeTranslator();
        using var worker = Create(translator);
        var results = new List<TranslatedResult>();
        worker.TranslationCompleted += r => results.Add(r);
        worker.Start();

        // 三句连续 Final：慢翻译期间全部入队，不得互相覆盖
        translator.DelayMs = 30;
        worker.EnqueueFinal("How are you?", 1, 1);
        worker.EnqueueFinal("I haven't seen you for a long time.", 1, 2);
        worker.EnqueueFinal("Where have you been?", 1, 3);

        await WaitForConditionAsync(() => results.Count >= 3, TimeSpan.FromSeconds(3));
        Assert.Equal(3, results.Count);
        Assert.Equal(1, results[0].UtteranceSeq);
        Assert.Equal(3, results[2].UtteranceSeq);
        Assert.All(results, r => Assert.False(r.IsPartial));
    }

    [Fact]
    public async Task SameUtterance_NewPartial_OverwritesOldDraft()
    {
        var translator = new FakeTranslator { Translate = (text, _) => text, DelayMs = 40 };
        using var worker = Create(translator);
        var results = new List<TranslatedResult>();
        worker.TranslationCompleted += r => results.Add(r);
        worker.Start();

        // 同一句 Partial 快速连发：旧草稿被覆盖，只应翻译最新一份
        worker.EnqueuePartial("H", 1, 5);
        worker.EnqueuePartial("Hello", 1, 5);
        worker.EnqueuePartial("Hello world", 1, 5);

        await WaitForConditionAsync(() => results.Count >= 1, TimeSpan.FromSeconds(3));
        Assert.Single(results);
        Assert.Equal("Hello world", results[0].ChineseText);
        Assert.True(results[0].IsPartial);
    }

    [Fact]
    public async Task FinalArrives_LatePartialResult_IsInvalidated()
    {
        var translator = new FakeTranslator { DelayMs = 120 };
        using var worker = Create(translator);
        var results = new List<TranslatedResult>();
        worker.TranslationCompleted += r => results.Add(r);
        worker.Start();

        // Partial-7 进槽开始慢翻译 → Final-7 落地 → 迟到的 Partial 译文必须被丢弃
        worker.EnqueuePartial("draft", 1, 7);
        await Task.Delay(20);
        worker.EnqueueFinal("final text", 1, 7);
        await WaitForConditionAsync(() => results.Any(r => !r.IsPartial), TimeSpan.FromSeconds(2));

        // 等待在途 Partial 翻译返回
        await Task.Delay(300);
        Assert.DoesNotContain(results, r => r.IsPartial);
    }

    [Fact]
    public async Task OldGeneration_Results_AreDiscarded()
    {
        long generation = 1;
        var translator = new FakeTranslator { DelayMs = 50 };
        using var worker = Create(translator, () => Volatile.Read(ref generation));
        var results = new List<TranslatedResult>();
        worker.TranslationCompleted += r => results.Add(r);
        worker.Start();

        worker.EnqueueFinal("old session text", 1, 1);
        await Task.Delay(10);           // 等翻译取出
        Volatile.Write(ref generation, 2); // 停止/重启 → GenerationId 递增
        await Task.Delay(200);

        Assert.Empty(results); // 旧会话结果不得污染新会话
    }

    [Fact]
    public async Task CancelPendingAndReset_ClearsQueueAndSlot()
    {
        var translator = new FakeTranslator { DelayMs = 0 };
        using var worker = Create(translator);
        var results = new List<TranslatedResult>();
        worker.TranslationCompleted += r => results.Add(r);
        worker.Start();

        worker.EnqueueFinal("a", 1, 1);
        worker.EnqueuePartial("b", 1, 2);
        worker.CancelPendingAndReset();
        await Task.Delay(150);

        Assert.Empty(results);
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }
        Assert.True(condition(), "等待超时");
    }
}
