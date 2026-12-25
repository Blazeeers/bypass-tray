namespace BypassTray.App.GraphView;

/// <summary>
/// Учёт анимаций вершин GraphCanvas: появление (350 мс). Завершившиеся анимации
/// снимаются по времени — когда активных нет, рендер-цикл GraphCanvas останавливается
/// (состояние покоя не перерисовывается).
/// «Известность» вершины (_appeared) сохраняется, пока вершина в модели: повторный
/// OnRender не перерегистрирует уже анимированную вершину (иначе цикл «снять →
/// перерегистрировать» бесконечно перезапускал бы анимацию). Вершина, покинувшая
/// модель, забывается через Forget — вернётся в модель — анимируется заново.
/// Часы внедряются для Unit-тестов.
/// </summary>
public sealed class GraphAnimationState
{
    public const double AppearMs = 350;

    private readonly List<string> _animating = [];
    private readonly Dictionary<string, DateTime> _appeared = [];
    private readonly Func<DateTime> _clock;

    public GraphAnimationState(Func<DateTime>? clock = null) => _clock = clock ?? (() => DateTime.UtcNow);

    public IReadOnlyList<string> Animating => _animating;

    /// <summary>Есть ли активные анимации (нужен ли рендер-цикл).</summary>
    public bool HasActive => _animating.Count > 0;

    /// <summary>Регистрирует новую вершину (анимация появления); false — вершина уже известна.</summary>
    public bool MarkAppeared(string id)
    {
        if (_appeared.ContainsKey(id))
            return false;
        _appeared[id] = _clock();
        _animating.Add(id);
        return true;
    }

    /// <summary>Вершина покинула модель: забыть (вернётся — анимируется заново).</summary>
    public void Forget(string id)
    {
        _animating.Remove(id);
        _appeared.Remove(id);
    }

    /// <summary>
    /// Прозрачность/масштаб появления вершины; false — вершина не анимируется
    /// (завершившаяся снимается из списка анимации здесь же; «известность» сохраняется).
    /// </summary>
    public bool TryGetAppearance(string id, out double alpha, out double scale)
    {
        alpha = 1;
        scale = 1;
        if (!_animating.Contains(id))
            return false;
        var progress = (_clock() - _appeared[id]).TotalMilliseconds / AppearMs;
        if (progress >= 1)
        {
            _animating.Remove(id);
            return false;
        }
        scale = 0.8 + 0.2 * progress;
        alpha = 0.4 + 0.6 * progress;
        return true;
    }

    /// <summary>Снимает завершившиеся анимации появления; возвращает число снятых.</summary>
    public int CleanCompleted()
    {
        var now = _clock();
        var finished = _animating
            .Where(id => (now - _appeared[id]).TotalMilliseconds > AppearMs)
            .ToList();
        foreach (var id in finished)
            _animating.Remove(id);
        return finished.Count;
    }
}