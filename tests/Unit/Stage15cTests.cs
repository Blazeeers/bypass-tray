using BypassTray.App.GraphView;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 15c: логика анимаций GraphCanvas — завершившиеся анимации снимаются по времени,
/// в состоянии покоя список анимируемых пуст и InvalidateVisual не запрашивается
/// (рендер-цикл CompositionTarget.Rendering выключен). Повторный OnRender не
/// перерегистрирует уже известную вершину (иначе анимация перезапускалась бы вечность).
/// </summary>
public class Stage15cTests
{
    // --- GraphAnimationState: чистая логика с внедрёнными часами ---

    [Fact]
    public void AppearedVertex_CleanedAfterAppearMs()
    {
        var now = DateTime.UtcNow;
        var state = new GraphAnimationState(() => now);
        Assert.True(state.MarkAppeared("v1"));
        Assert.True(state.HasActive);

        now = now.AddMilliseconds(GraphAnimationState.AppearMs - 50);
        Assert.True(state.TryGetAppearance("v1", out var alpha, out var scale));
        Assert.True(alpha < 1 && scale < 1);

        now = now.AddMilliseconds(100); // > AppearMs от момента появления
        Assert.Equal(1, state.CleanCompleted());
        Assert.Empty(state.Animating);
        Assert.False(state.HasActive);
        Assert.False(state.TryGetAppearance("v1", out alpha, out scale));
        Assert.Equal(1, alpha);
        Assert.Equal(1, scale);
    }

    [Fact]
    public void MarkAppeared_Twice_SecondIsNoOp()
    {
        var state = new GraphAnimationState();
        Assert.True(state.MarkAppeared("v1"));
        Assert.False(state.MarkAppeared("v1"));
        Assert.Single(state.Animating);
    }

    [Fact]
    public void KnownVertex_NotReAnimatedAfterClean()
    {
        // Главная гарантия от busy loop: после завершения анимации повторная регистрация
        // той же вершины (OnRender на каждом кадре) НЕ перезапускает анимацию.
        var now = DateTime.UtcNow;
        var state = new GraphAnimationState(() => now);
        state.MarkAppeared("v1");
        now = now.AddMilliseconds(GraphAnimationState.AppearMs + 10);
        state.CleanCompleted();
        Assert.False(state.HasActive);

        for (var i = 0; i < 100; i++)
        {
            now = now.AddMilliseconds(16);
            Assert.False(state.MarkAppeared("v1")); // вершина известна — анимации нет
            state.CleanCompleted();
        }
        Assert.False(state.HasActive);
        Assert.Empty(state.Animating);
    }

    [Fact]
    public void ForgetThenReturn_AnimatedAgain()
    {
        var now = DateTime.UtcNow;
        var state = new GraphAnimationState(() => now);
        state.MarkAppeared("v1");
        now = now.AddMilliseconds(GraphAnimationState.AppearMs + 10);
        state.CleanCompleted();

        state.Forget("v1"); // вершина покинула модель
        Assert.False(state.HasActive);

        Assert.True(state.MarkAppeared("v1")); // вернулась — анимируется заново
        Assert.True(state.TryGetAppearance("v1", out var alpha, out _));
        Assert.True(alpha < 1);
    }

    // --- GraphCanvas: рендер-цикл включается только на время анимаций ---

    [Fact]
    public void GraphCanvas_RenderLoop_StopsAfterAnimationsComplete()
    {
        RunOnSta(() =>
        {
            // Детерминированный тайминг: внедрённые часы вместо Thread.Sleep + реального
            // DateTime.UtcNow. Реальные часы не монотонны (шаг системных часов назад во
            // время Sleep), и зазор Sleep(400) против AppearMs=350 был бы хрупким —
            // причина флакаемости этапа 4. Проверки те же: цикл включается на время
            // анимаций, завершившаяся анимация даёт финальный кадр и стоп, покой не
            // перерисовывается и не перезапускает цикл.
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var canvas = new GraphCanvas(() => now);
            Assert.False(canvas.IsRenderLoopRunning);

            canvas.Animations.MarkAppeared("v1");
            canvas.EnsureRenderLoopForTest();
            Assert.True(canvas.IsRenderLoopRunning);

            var invalidations = 0;
            canvas.StepAnimations(() => invalidations++); // анимация ещё идёт (часы не продвинуты)
            Assert.Equal(1, invalidations);
            Assert.True(canvas.IsRenderLoopRunning);

            now = now.AddMilliseconds(GraphAnimationState.AppearMs + 50); // анимация завершена
            canvas.StepAnimations(() => invalidations++); // завершившаяся: финальный кадр, затем стоп
            Assert.Equal(2, invalidations);
            Assert.False(canvas.IsRenderLoopRunning);

            // Покой: повторный шаг не запрашивает перерисовку и не перезапускает цикл.
            canvas.StepAnimations(() => invalidations++);
            Assert.Equal(2, invalidations);
            Assert.False(canvas.IsRenderLoopRunning);
            Assert.Empty(canvas.Animations.Animating);
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); } catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(10));
        if (error is not null)
            Assert.Fail("STA-поток: " + error);
        Assert.False(thread.IsAlive);
    }
}