using System.Globalization;
using System.Text;
using ClickZen.Core.Geometry;
using ClickZen.Core.Input;
using ClickZen.Core.Recording;
using ClickZen.Core.Variables;
using Microsoft.Extensions.Logging;

namespace ClickZen.Core.Automation;

/// <summary>
/// Executes a <see cref="Scheme"/> against one device.
/// <para>Round semantics:</para>
/// <list type="number">
/// <item>Take the newest frame (a frame captured after the last input action, if there was one).</item>
/// <item>Visit enabled tasks by priority (desc), then list order. Skip tasks that are disabled,
///       over their run limit, or still cooling down (cooldown counts from the end of the last run).
///       Each task repeats <see cref="AutomationTask.RunsPerRound"/> times within the round.</item>
/// <item>Check the task's precondition, then each rule in order; a matching rule runs its actions.
///       As soon as an action touched the screen, later conditions use a fresh frame.</item>
/// <item>Sleep <see cref="SchemeSettings.CheckIntervalMs"/>.</item>
/// </list>
/// Cancellation stops immediately, including inside waits and recordings.
/// </summary>
public sealed class AutomationEngine
{
    private readonly Scheme _scheme;
    private readonly EngineEnvironment _env;
    private readonly Humanizer _humanizer;
    private readonly VariableStore _globals;
    private readonly Dictionary<string, TemplateAsset> _templates;
    private readonly Dictionary<string, TaskRuntime> _runtime = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Expression?> _expressions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _warnedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<Condition, bool> _lastConditionResults = [];
    private readonly Dictionary<(string Label, ConditionGroup Group), bool> _lastGroupResults = [];
    private long _startMs;
    private bool _needFreshFrame;
    private long _actionFrameSequence = -1;
    private TaskOrientation? _seenOrientation;
    private EngineState _state = EngineState.Idle;

    public AutomationEngine(Scheme scheme, EngineEnvironment env)
    {
        _scheme = scheme ?? throw new ArgumentNullException(nameof(scheme));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        _humanizer = new Humanizer(env.Random);
        _globals = env.GlobalVariables ?? new VariableStore();
        Variables = new VariableStore(_globals);
        _templates = scheme.Templates.Where(t => !string.IsNullOrEmpty(t.Id))
            .GroupBy(t => t.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var t in scheme.Tasks)
        {
            _runtime[t.Id] = new TaskRuntime();
        }
    }

    /// <summary>Scheme-scope variables (falls through to the global store).</summary>
    public VariableStore Variables { get; }

    public Scheme Scheme => _scheme;

    public EngineState State
    {
        get => _state;
        private set
        {
            if (_state != value)
            {
                _state = value;
                StateChanged?.Invoke(this, value);
            }
        }
    }

    public long Rounds { get; private set; }

    public IReadOnlyDictionary<string, TaskRuntime> Runtime => _runtime;

    public event EventHandler<EngineLogEntry>? Log;
    public event EventHandler<TaskFiredEventArgs>? TaskFired;
    public event EventHandler<EngineState>? StateChanged;

    /// <summary>Initialises variables and per-task state; called automatically by <see cref="RunAsync"/>.</summary>
    public void Reset()
    {
        foreach (var def in _scheme.Variables.Where(d => !string.IsNullOrWhiteSpace(d.Name)))
        {
            var initial = def.Initial.ConvertTo(def.Type);
            if (def.Scope == VariableScope.Global)
            {
                // Another device may already be running with this global – do not reset it.
                if (!_globals.Contains(def.Name))
                {
                    _globals.Declare(def.Name, def.Type, initial);
                }
            }
            else
            {
                Variables.Declare(def.Name, def.Type, initial);
            }
        }

        foreach (var rt in _runtime.Values)
        {
            rt.LastRunEndMs = null;
            rt.RunCount = 0;
            rt.Disabled = false;
            rt.LastRule = null;
        }

        Rounds = 0;
        _startMs = _env.Clock.ElapsedMs;
        _needFreshFrame = false;
        _actionFrameSequence = -1;
        _seenOrientation = null;
    }

    /// <summary>Runs until cancelled, a Stop action fires, the time limit elapses, or <paramref name="maxRounds"/> is reached.</summary>
    public async Task RunAsync(CancellationToken ct, int maxRounds = 0)
    {
        Reset();
        State = EngineState.Running;
        Emit(LogLevel.Information, $"Scheme \"{_scheme.Name}\" started", null);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var keepGoing = await RunRoundAsync(ct);
                if (!keepGoing)
                {
                    break;
                }

                if (maxRounds > 0 && Rounds >= maxRounds)
                {
                    break;
                }

                if (_scheme.Settings.MaxRunSeconds > 0 && _env.Clock.ElapsedMs - _startMs >= _scheme.Settings.MaxRunSeconds * 1000L)
                {
                    Emit(LogLevel.Information, "Time limit reached", null);
                    break;
                }

                await _env.Clock.DelayAsync(TimeSpan.FromMilliseconds(Math.Max(0, _scheme.Settings.CheckIntervalMs)), ct);
            }

            State = EngineState.Stopped;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            State = EngineState.Stopped;
        }
        catch (Exception ex)
        {
            State = EngineState.Faulted;
            Emit(LogLevel.Error, $"Engine stopped by an error: {ex.Message}", null);
            _env.Logger?.LogError(ex, "Automation engine faulted ({Device})", _env.DeviceLabel);
        }
        finally
        {
            if (_scheme.Settings.ClearVariablesOnStop)
            {
                Variables.Clear();
            }

            Emit(LogLevel.Information, $"Scheme \"{_scheme.Name}\" stopped after {Rounds} round(s)", null);
        }
    }

    private readonly record struct TaskRunResult(bool StopScheme, bool StopRepeats, Frame CurrentFrame);

    /// <summary>
    /// Evaluates every task in priority order, repeating each <see cref="AutomationTask.RunsPerRound"/> times.
    /// Returns false when a Stop(Scheme) action fired.
    /// </summary>
    public async Task<bool> RunRoundAsync(CancellationToken ct)
    {
        Rounds++;
        var frame = await NextFrameAsync(ct);
        if (frame is null)
        {
            WarnOnce("noframe", "No screen image available yet – waiting for the device.", null);
            return true;
        }

        var ordered = _scheme.Tasks.Select((t, i) => (t, i))
            .Where(x => x.t.Enabled)
            .OrderByDescending(x => x.t.Priority).ThenBy(x => x.i)
            .Select(x => x.t);

        foreach (var task in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var rt = _runtime.TryGetValue(task.Id, out var r) ? r : _runtime[task.Id] = new TaskRuntime();
            if (rt.Disabled || (task.RunLimit > 0 && rt.RunCount >= task.RunLimit))
            {
                continue;
            }

            var now = _env.Clock.ElapsedMs;
            if (rt.LastRunEndMs is { } last && now - last < task.CooldownMs)
            {
                continue;
            }

            // Cooldown is checked once per round; repeats belong to the same task execution.
            var repeats = Math.Max(1, task.RunsPerRound);
            for (var repeat = 0; repeat < repeats; repeat++)
            {
                ct.ThrowIfCancellationRequested();
                if (rt.Disabled || (task.RunLimit > 0 && rt.RunCount >= task.RunLimit))
                {
                    break;
                }

                // Tasks made for the other screen orientation wait (no run count, no cooldown) until the screen turns.
                var screen = ScreenSize(frame);
                NoteOrientation(screen);
                if (!TaskOrientations.RunsOn(task, _scheme.RefSize, screen))
                {
                    break;
                }

                var result = await RunTaskOnceAsync(task, rt, frame, screen, ct);
                frame = result.CurrentFrame;
                if (result.StopScheme)
                {
                    return false;
                }

                if (result.StopRepeats)
                {
                    break;
                }
            }
        }

        return true;
    }

    private async Task<TaskRunResult> RunTaskOnceAsync(AutomationTask task, TaskRuntime rt, Frame frame, SizeI screen, CancellationToken ct)
    {
        var ctx = new EvalContext(frame, screen, task, rt);
        var preLabel = $"{task.Name}: precondition";
        if (task.PreconditionLoopWait)
        {
            if (!await WaitUntilAsync(task.Precondition, task, preLabel, ctx, task.PreconditionLoopWaitTimeoutMs, ct))
            {
                // 前置条件超时或方案到时：跳过该任务的剩余重复
                return new(false, true, ctx.Frame);
            }
        }
        else if (!EvalGroup(task.Precondition, ctx, preLabel))
        {
            return new(false, true, ctx.Frame);
        }

        // A match found by the precondition is visible to every rule; a rule's own match only to itself.
        var preMatch = ctx.LastMatch;
        var preScore = ctx.LastScore;
        var fired = false;
        var stopRepeats = false;
        foreach (var rule in task.Rules.Where(r => r.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            ctx.LastMatch = preMatch;
            ctx.LastScore = preScore;
            var ruleLabel = string.IsNullOrEmpty(rule.Name) ? $"{task.Name}: rule" : $"{task.Name} / {rule.Name}";
            if (rule.LoopWait)
            {
                // 循环等待该规则条件满足（受该规则的超时约束）后再执行
                if (!await WaitUntilAsync(rule.When, task, ruleLabel, ctx, rule.LoopWaitTimeoutMs, ct))
                {
                    // 超时或方案到时：结束该任务本次执行，不跑后续规则或重复
                    stopRepeats = true;
                    break;
                }
            }
            else if (!EvalGroup(rule.When, ctx, ruleLabel))
            {
                continue;
            }

            fired = true;
            rt.LastRule = rule.Name;
            TaskFired?.Invoke(this, new TaskFiredEventArgs(task.Id, task.Name, rule.Name,
                ctx.LastMatch is { } m ? new MatchResult(true, ctx.LastScore, new RectI(m.X, m.Y, 0, 0)) : null));
            Emit(LogLevel.Information, string.IsNullOrEmpty(rule.Name) ? $"{task.Name}: triggered" : $"{task.Name} / {rule.Name}: triggered", task.Id);

            await ExecuteRuleAsync(rule, ctx, ct);
            if (ctx.StopScheme)
            {
                Emit(LogLevel.Information, $"{task.Name}: stop requested", task.Id);
                rt.RunCount++;
                rt.LastRunEndMs = _env.Clock.ElapsedMs;
                return new(true, true, ctx.Frame);
            }

            var rotated = false;
            if (ctx.TouchedScreen)
            {
                frame = await NextFrameAsync(ct) ?? frame;
                ctx.Frame = frame;
                ctx.TouchedScreen = false;
                var after = ScreenSize(frame);
                rotated = TaskOrientations.Of(after) != TaskOrientations.Of(ctx.Screen);
                ctx.Screen = after;
            }

            // 执行后同步外层 frame，供同轮后续任务与重复使用
            frame = ctx.Frame;

            // After a rotation the task's coordinates (and the precondition's match) belong to the old orientation.
            if (rule.StopAfterMatch || rt.Disabled || rotated)
            {
                stopRepeats = rt.Disabled || rotated;
                break;
            }

            if (!TaskOrientations.RunsOn(task, _scheme.RefSize, ctx.Screen))
            {
                Emit(LogLevel.Information, $"{task.Name}: orientation changed during loop wait, stopping task", task.Id);
                stopRepeats = true;
                break;
            }
        }

        if (fired)
        {
            rt.RunCount++;
            rt.LastRunEndMs = _env.Clock.ElapsedMs;
        }

        return new(false, stopRepeats, ctx.Frame);
    }

    // ------------------------------------------------------------------ frames

    private async Task<Frame?> NextFrameAsync(CancellationToken ct)
    {
        if (_needFreshFrame)
        {
            _needFreshFrame = false;
            return await _env.Frames.WaitForFrameAsync(_actionFrameSequence, _env.FreshFrameTimeout, ct);
        }

        return _env.Frames.Latest ?? await _env.Frames.WaitForFrameAsync(-1, _env.FreshFrameTimeout, ct);
    }

    /// <summary>
    /// Device screen for <paramref name="frame"/>, in the frame's orientation: right after a rotation the reported
    /// screen size and the newest frame can disagree for a moment.
    /// </summary>
    private SizeI ScreenSize(Frame frame)
    {
        var s = _env.ScreenSize();
        return s.IsEmpty ? frame.Size : RefScaling.Oriented(s, frame.Size);
    }

    /// <summary>The reference size for coordinates on <paramref name="screen"/>: the scheme's, in the screen's orientation.</summary>
    private SizeI RefSize(SizeI screen) => _scheme.RefSize.IsEmpty ? screen : RefScaling.Oriented(_scheme.RefSize, screen);

    /// <summary>Logs, once per change of the screen orientation, which tasks wait because they were made for the other one.</summary>
    private void NoteOrientation(SizeI screen)
    {
        var o = TaskOrientations.Of(screen);
        if (_seenOrientation == o)
        {
            return;
        }

        _seenOrientation = o;
        var enabled = _scheme.Tasks.Where(t => t.Enabled).ToList();
        var skipped = enabled.Where(t => !TaskOrientations.RunsOn(t, _scheme.RefSize, screen))
            .Select(t => string.IsNullOrWhiteSpace(t.Name) ? t.Id : t.Name)
            .ToList();
        if (skipped.Count == 0)
        {
            return;
        }

        var names = string.Join(", ", skipped.Take(5)) + (skipped.Count > 5 ? $" (+{skipped.Count - 5})" : "");
        var other = o == TaskOrientation.Landscape ? "portrait" : "landscape";
        Emit(skipped.Count == enabled.Count ? LogLevel.Warning : LogLevel.Information,
            $"Screen is {o.ToString().ToLowerInvariant()} ({screen}): skipping {skipped.Count} task(s) made for {other}: {names}", null);
    }

    // ------------------------------------------------------------------ conditions

    /// <summary>
    /// Polls <paramref name="group"/> until it holds, <paramref name="timeoutMs"/> elapses, or the scheme's time limit is reached.
    /// Used for both a task's precondition and a rule's conditions.
    /// </summary>
    private async Task<bool> WaitUntilAsync(ConditionGroup group, AutomationTask task, string label,
        EvalContext ctx, int timeoutMs, CancellationToken ct)
    {
        var waitStart = _env.Clock.ElapsedMs;
        var interval = Math.Max(0, _scheme.Settings.CheckIntervalMs);
        var first = true;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (_scheme.Settings.MaxRunSeconds > 0 &&
                _env.Clock.ElapsedMs - _startMs >= _scheme.Settings.MaxRunSeconds * 1000L)
            {
                Emit(LogLevel.Information, $"Time limit reached while waiting for {label}", task.Id);
                return false;
            }

            if (timeoutMs > 0 && _env.Clock.ElapsedMs - waitStart >= timeoutMs)
            {
                Emit(LogLevel.Warning, $"{label}: loop wait timed out", task.Id);
                return false;
            }

            if (!first)
            {
                if (interval > 0)
                {
                    await _env.Clock.DelayAsync(TimeSpan.FromMilliseconds(interval), ct);
                }

                var frame = await NextFrameAsync(ct);
                if (frame is null)
                {
                    continue;
                }

                ctx.Frame = frame;
                ctx.Screen = ScreenSize(frame);
            }

            first = false;

            // 每次重新评估；不沿用上一次的 match，避免误用坐标
            ctx.LastMatch = null;
            ctx.LastScore = 0;

            if (!TaskOrientations.RunsOn(task, _scheme.RefSize, ctx.Screen))
            {
                // 方向不对：继续等转回来（仍受超时/取消约束）
                continue;
            }

            if (EvalGroup(group, ctx, label))
            {
                return true;
            }
        }
    }

    private sealed class EvalContext(Frame frame, SizeI screen, AutomationTask task, TaskRuntime runtime)
    {
        public Frame Frame { get; set; } = frame;
        /// <summary>Device screen of <see cref="Frame"/> (updated with it).</summary>
        public SizeI Screen { get; set; } = screen;
        public AutomationTask Task { get; } = task;
        public TaskRuntime Runtime { get; } = runtime;

        /// <summary>Centre of the latest successful image match, in current device pixels.</summary>
        public PointI? LastMatch { get; set; }

        public double LastScore { get; set; }
        public bool TouchedScreen { get; set; }
        public bool StopScheme { get; set; }
    }

    /// <summary>
    /// All: true unless a child is false (empty → true).
    /// Any: true if a child is true (empty → false).
    /// None: true unless a child is true (empty → true).
    /// Children are evaluated left to right and short-circuit.
    /// Logs each evaluated condition and, when <paramref name="label"/> is given, the group's result,
    /// both only when the result is seen for the first time or differs from the previous one.
    /// </summary>
    private bool EvalGroup(ConditionGroup group, EvalContext ctx, string? label = null, int depth = 0)
    {
        var result = Evaluate(group, ctx, depth);
        if (label is not null)
        {
            var key = (label, group);
            if (!_lastGroupResults.TryGetValue(key, out var prev) || prev != result)
            {
                _lastGroupResults[key] = result;
                Emit(LogLevel.Debug, $"{label} [{group.Logic}] = {result}", ctx.Task.Id);
            }
        }

        return result;
    }

    private bool Evaluate(ConditionGroup group, EvalContext ctx, int depth)
    {
        var indent = new string(' ', depth * 2);
        foreach (var c in group.Conditions.Where(c => c.Enabled))
        {
            var v = EvalCondition(c, ctx);
            if (!_lastConditionResults.TryGetValue(c, out var prev) || prev != v)
            {
                _lastConditionResults[c] = v;
                Emit(LogLevel.Debug, $"{indent}  condition {Describe(c)} = {v}", ctx.Task.Id);
            }
            switch (group.Logic)
            {
                case GroupLogic.All when !v: return false;
                case GroupLogic.Any when v: return true;
                case GroupLogic.None when v: return false;
            }
        }

        foreach (var g in group.Groups)
        {
            var v = Evaluate(g, ctx, depth + 1);
            switch (group.Logic)
            {
                case GroupLogic.All when !v: return false;
                case GroupLogic.Any when v: return true;
                case GroupLogic.None when v: return false;
            }
        }

        return group.Logic != GroupLogic.Any;
    }

    private static string Describe(Condition c) =>
        !string.IsNullOrWhiteSpace(c.Label) ? $"\"{c.Label}\"" : c switch
        {
            ImageCondition ic => $"image(\"{ic.TemplateId}\", expectFound={ic.ExpectFound})",
            ColorCondition cc => $"color({cc.Color}, expectMatch={cc.ExpectMatch})",
            ExpressionCondition ec => $"expression({ec.Expression})",
            ElapsedCondition el => $"elapsed(>={el.AtLeastMs}ms, since={el.Since})",
            _ => c.GetType().Name,
        };

    private bool EvalCondition(Condition c, EvalContext ctx) => c switch
    {
        ImageCondition ic => EvalImage(ic, ctx),
        ColorCondition cc => EvalColor(cc, ctx),
        ExpressionCondition ec => EvalExpression(ec.Expression, ctx, ctx.Task.Id)?.AsBool ?? false,
        ElapsedCondition el => EvalElapsed(el, ctx),
        _ => false,
    };

    private bool EvalImage(ImageCondition ic, EvalContext ctx) => MatchImage(ic, ctx) is { } found
        ? ic.ExpectFound ? found : !found
        : !ic.ExpectFound;

    /// <summary>
    /// Runs the image match and stores its centre in <see cref="EvalContext.LastMatch"/> when found.
    /// Returns null when the template or search area is invalid, otherwise whether the image was found.
    /// </summary>
    private bool? MatchImage(ImageCondition ic, EvalContext ctx)
    {
        if (!_templates.TryGetValue(ic.TemplateId, out var template) || template.Png.Length == 0)
        {
            WarnOnce("tpl:" + ic.TemplateId, $"{ctx.Task.Name}: template is missing", ctx.Task.Id);
            return null;
        }

        var frame = ctx.Frame;
        var refSize = RefSize(ctx.Screen);
        var map = new FrameToDevice(frame.Size, ctx.Screen);
        var deviceArea = ic.Area.IsEmpty
            ? new RectI(0, 0, ctx.Screen.Width, ctx.Screen.Height)
            : RefScaling.Scale(ic.Area, refSize, ctx.Screen);
        var frameArea = map.DeviceToFrameRect(deviceArea);
        if (frameArea.IsEmpty)
        {
            return null;
        }

        var scale = ((double)frame.Width / refSize.Width + (double)frame.Height / refSize.Height) / 2;
        var result = _env.Matcher.Match(frame, frameArea, template, scale, ic);
        if (result.Found)
        {
            ctx.LastMatch = map.ClampToDevice(map.FrameToDevicePoint(result.Center));
            ctx.LastScore = result.Score;
        }

        return result.Found;
    }

    private bool EvalColor(ColorCondition cc, EvalContext ctx)
    {
        if (!TryParseColor(cc.Color, out var r, out var g, out var b))
        {
            WarnOnce("color:" + cc.Color, $"{ctx.Task.Name}: invalid colour \"{cc.Color}\"", ctx.Task.Id);
            return false;
        }

        var map = new FrameToDevice(ctx.Frame.Size, ctx.Screen);
        var device = RefScaling.Scale(cc.Point, RefSize(ctx.Screen), ctx.Screen);
        var fp = map.DeviceToFramePoint(device).Round();
        if (fp.X < 0 || fp.Y < 0 || fp.X >= ctx.Frame.Width || fp.Y >= ctx.Frame.Height)
        {
            return false;
        }

        var (pr, pg, pb) = ctx.Frame.PixelAt(fp.X, fp.Y);
        var tol = Math.Clamp(cc.Tolerance, 0, 255);
        var match = Math.Abs(pr - r) <= tol && Math.Abs(pg - g) <= tol && Math.Abs(pb - b) <= tol;
        return cc.ExpectMatch ? match : !match;
    }

    internal static bool TryParseColor(string text, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        var s = text.Trim().TrimStart('#');
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
        {
            return false;
        }

        r = (byte)(v >> 16);
        g = (byte)(v >> 8);
        b = (byte)v;
        return true;
    }

    private bool EvalElapsed(ElapsedCondition el, EvalContext ctx)
    {
        var now = _env.Clock.ElapsedMs;
        return el.Since switch
        {
            ElapsedSince.SchemeStart => now - _startMs >= el.AtLeastMs,
            _ => ctx.Runtime.LastRunEndMs is not { } last || now - last >= el.AtLeastMs,
        };
    }

    private VariableValue? EvalExpression(string source, EvalContext ctx, string? taskId)
    {
        if (!_expressions.TryGetValue(source, out var expr))
        {
            if (!Expression.TryParse(source, out expr, out var err))
            {
                WarnOnce("parse:" + source, $"Invalid expression \"{source}\": {err}", taskId);
            }

            _expressions[source] = expr;
        }

        if (expr is null)
        {
            return null;
        }

        try
        {
            return expr.Evaluate(new StoreExpressionContext(Variables, BuildExtras(ctx), _env.Random));
        }
        catch (ExpressionException ex)
        {
            WarnOnce("eval:" + source, $"Expression \"{source}\" failed: {ex.Message}", taskId);
            return null;
        }
    }

    private Dictionary<string, VariableValue> BuildExtras(EvalContext ctx)
    {
        var d = new Dictionary<string, VariableValue>(StringComparer.Ordinal)
        {
            ["$task.runs"] = ctx.Runtime.RunCount,
            ["$elapsed"] = _env.Clock.ElapsedMs - _startMs,
            ["$screen.width"] = ctx.Screen.Width,
            ["$screen.height"] = ctx.Screen.Height,
        };
        if (ctx.LastMatch is { } m)
        {
            d["$match.x"] = m.X;
            d["$match.y"] = m.Y;
            d["$match.score"] = ctx.LastScore;
        }

        return d;
    }

    // ------------------------------------------------------------------ actions

    private async Task ExecuteRuleAsync(Rule rule, EvalContext ctx, CancellationToken ct)
    {
        IReadOnlyList<AutomationAction> actions = rule.Then;
        if (rule.Pick == RulePick.RandomOne)
        {
            var branches = rule.Branches;
            var idx = _humanizer.PickWeighted(branches.Select(b => b.Weight).ToArray());
            if (idx < 0)
            {
                return;
            }

            actions = branches[idx].Actions;
            if (!string.IsNullOrEmpty(branches[idx].Name))
            {
                Emit(LogLevel.Debug, $"  branch: {branches[idx].Name}", ctx.Task.Id);
            }
        }

        foreach (var action in actions.Where(a => a.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ExecuteActionAsync(action, ctx, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Emit(LogLevel.Warning, $"{ctx.Task.Name}: {ActionName(action)} failed: {ex.Message}", ctx.Task.Id);
                _env.Logger?.LogWarning(ex, "Action {Action} failed ({Device})", ActionName(action), _env.DeviceLabel);
            }

            if (ctx.StopScheme || ctx.Runtime.Disabled)
            {
                return;
            }

            var delay = _humanizer.Delay(action.DelayAfterMs ?? _scheme.Settings.DefaultDelayAfterMs, _scheme.Settings.Humanize);
            if (delay > 0)
            {
                await _env.Clock.DelayAsync(TimeSpan.FromMilliseconds(delay), ct);
            }
        }
    }

    private async Task ExecuteActionAsync(AutomationAction action, EvalContext ctx, CancellationToken ct)
    {
        var h = _scheme.Settings.Humanize;
        switch (action)
        {
            case TapAction tap:
            {
                PointI? match = null;
                if (tap.Target.Kind == TargetKind.ImageMatch)
                {
                    if (!await TryMatchTargetAsync(tap.Target, ctx, ct))
                    {
                        break;
                    }

                    match = ctx.LastMatch;
                }

                for (var i = 0; i < Math.Max(1, tap.Count); i++)
                {
                    var p = ResolveTarget(tap.Target, ctx, jitter: true, explicitMatch: match);
                    await _env.Input.TapAsync(p, Math.Max(1, _humanizer.Duration(60, h)), ct);
                    MarkTouched(ctx);
                    if (i < tap.Count - 1)
                    {
                        await _env.Clock.DelayAsync(TimeSpan.FromMilliseconds(_humanizer.Delay(tap.IntervalMs, h)), ct);
                    }
                }

                break;
            }

            case LongPressAction lp:
            {
                PointI? match = null;
                if (lp.Target.Kind == TargetKind.ImageMatch)
                {
                    if (!await TryMatchTargetAsync(lp.Target, ctx, ct))
                    {
                        break;
                    }

                    match = ctx.LastMatch;
                }

                await _env.Input.TapAsync(ResolveTarget(lp.Target, ctx, jitter: true, explicitMatch: match), Math.Max(50, _humanizer.Duration(lp.DurationMs, h)), ct);
                MarkTouched(ctx);
                break;
            }

            case SwipeAction sw:
            {
                PointI? fromMatch = null;
                if (sw.From.Kind == TargetKind.ImageMatch)
                {
                    if (!await TryMatchTargetAsync(sw.From, ctx, ct))
                    {
                        break;
                    }

                    fromMatch = ctx.LastMatch;
                }

                PointI? toMatch = null;
                if (sw.To.Kind == TargetKind.ImageMatch)
                {
                    if (!await TryMatchTargetAsync(sw.To, ctx, ct))
                    {
                        break;
                    }

                    toMatch = ctx.LastMatch;
                }

                var from = ResolveTarget(sw.From, ctx, jitter: true, explicitMatch: fromMatch);
                var to = ResolveTarget(sw.To, ctx, jitter: true, explicitMatch: toMatch);
                var path = _humanizer.SwipePath(from, to, Math.Max(20, _humanizer.Duration(sw.DurationMs, h)), h);
                await _env.Input.StrokeAsync(path, ct);
                MarkTouched(ctx);
                break;
            }

            case KeyAction key:
                await _env.Input.KeyAsync(key.KeyCode, ct);
                MarkTouched(ctx);
                break;

            case TextAction text:
                await _env.Input.TextAsync(Interpolate(text.Text, ctx), ct);
                MarkTouched(ctx);
                break;

            case WaitAction wait:
            {
                var ms = wait.MaxMs > wait.MinMs ? _humanizer.Between(wait.MinMs, wait.MaxMs) : _humanizer.Delay(wait.MinMs, h);
                await _env.Clock.DelayAsync(TimeSpan.FromMilliseconds(Math.Max(0, ms)), ct);
                break;
            }

            case PlayRecordingAction pr:
            {
                var doc = _env.ResolveRecording?.Invoke(pr.Recording);
                if (doc is null)
                {
                    Emit(LogLevel.Warning, $"{ctx.Task.Name}: recording \"{pr.Recording}\" not found", ctx.Task.Id);
                    break;
                }

                var player = new RecordingPlayer(_env.Input, _env.Clock, _humanizer);
                await player.PlayAsync(doc, new PlaybackOptions { Speed = pr.Speed, Loops = Math.Max(1, pr.Loops), Humanize = h },
                    ctx.Screen, _env.DpScale, ct);
                MarkTouched(ctx);
                break;
            }

            case SetVariableAction sv:
            {
                var value = EvalExpression(sv.Expression, ctx, ctx.Task.Id);
                if (value is { } v && !string.IsNullOrWhiteSpace(sv.Variable))
                {
                    Variables.Set(sv.Variable, v, VariableChangeSource.Engine);
                    Emit(LogLevel.Debug, $"  {sv.Variable} = {Variables.Get(sv.Variable)}", ctx.Task.Id);
                }

                break;
            }

            case AdbShellAction sh:
            {
                if (_env.Shell is null)
                {
                    WarnOnce("noshell", "ADB shell is not available for this device", ctx.Task.Id);
                    break;
                }

                var output = await _env.Shell.ShellAsync(Interpolate(sh.Command, ctx), sh.AsRoot, ct);
                if (!string.IsNullOrWhiteSpace(sh.OutputVariable))
                {
                    Variables.Set(sh.OutputVariable, VariableValue.Parse(output.Trim()), VariableChangeSource.Engine);
                }

                break;
            }

            case LogAction log:
            {
                var message = $"{ctx.Task.Name}: {Interpolate(log.Message, ctx)}";
                if (log.Progress)
                {
                    EmitProgress(message, ctx.Task.Id);
                }
                else
                {
                    Emit(LogLevel.Information, message, ctx.Task.Id);
                }

                break;
            }

            case StopAction stop:
                if (stop.Scope == StopScope.Scheme)
                {
                    ctx.StopScheme = true;
                }
                else
                {
                    ctx.Runtime.Disabled = true;
                    Emit(LogLevel.Information, $"{ctx.Task.Name}: task disabled", ctx.Task.Id);
                }

                break;
        }
    }

    private void MarkTouched(EvalContext ctx)
    {
        ctx.TouchedScreen = true;
        _needFreshFrame = true;
        _actionFrameSequence = Math.Max(_actionFrameSequence, ctx.Frame.Sequence);
    }

    /// <summary>
    /// Matches an image-match target on the latest frame; with <see cref="Target.LoopWait"/> enabled,
    /// keeps polling until the image is found or <see cref="Target.LoopWaitTimeoutMs"/> elapses.
    /// Returns false when the action must be skipped.
    /// </summary>
    private async Task<bool> TryMatchTargetAsync(Target t, EvalContext ctx, CancellationToken ct)
    {
        var cond = t.Match;
        if (cond is null || string.IsNullOrEmpty(cond.TemplateId))
        {
            Emit(LogLevel.Warning, $"{ctx.Task.Name}: image match target has no template, action skipped", ctx.Task.Id);
            return false;
        }

        var waitStart = _env.Clock.ElapsedMs;
        var interval = Math.Max(1, _scheme.Settings.CheckIntervalMs);
        var first = true;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (_scheme.Settings.MaxRunSeconds > 0 &&
                _env.Clock.ElapsedMs - _startMs >= _scheme.Settings.MaxRunSeconds * 1000L)
            {
                Emit(LogLevel.Warning, $"{ctx.Task.Name}: image match target stopped (scheme time limit reached)", ctx.Task.Id);
                return false;
            }

            if (first)
            {
                var frame = await NextFrameAsync(ct) ?? ctx.Frame;
                ctx.Frame = frame;
                ctx.Screen = ScreenSize(frame);
            }
            else
            {
                await _env.Clock.DelayAsync(TimeSpan.FromMilliseconds(interval), ct);
                var frame = await NextFrameAsync(ct);
                if (frame is null)
                {
                    continue;
                }

                ctx.Frame = frame;
                ctx.Screen = ScreenSize(frame);
            }

            first = false;
            ctx.LastMatch = null;
            ctx.LastScore = 0;
            var found = MatchImage(cond, ctx);
            if (found == true)
            {
                Emit(LogLevel.Debug, $"{ctx.Task.Name}: image target \"{cond.TemplateId}\" matched at {ctx.LastMatch} (score {ctx.LastScore:F2})", ctx.Task.Id);
                return true;
            }

            // Missing template asset or invalid search area cannot be fixed by waiting.
            if (found is null || !t.LoopWait)
            {
                Emit(LogLevel.Warning, $"{ctx.Task.Name}: image target \"{cond.TemplateId}\" not found, action skipped", ctx.Task.Id);
                return false;
            }

            if (t.LoopWaitTimeoutMs > 0 && _env.Clock.ElapsedMs - waitStart >= t.LoopWaitTimeoutMs)
            {
                Emit(LogLevel.Warning, $"{ctx.Task.Name}: image target \"{cond.TemplateId}\" timed out, action skipped", ctx.Task.Id);
                return false;
            }
        }
    }

    private PointI ResolveTarget(Target t, EvalContext ctx, bool jitter, PointI? explicitMatch = null)
    {
        var refSize = RefSize(ctx.Screen);
        PointI p;
        switch (t.Kind)
        {
            case TargetKind.LastMatch or TargetKind.ImageMatch when (explicitMatch ?? ctx.LastMatch) is { } m:
                p = m;
                break;
            case TargetKind.RandomInArea when !t.Area.IsEmpty:
                p = _humanizer.PointIn(RefScaling.Scale(t.Area, refSize, ctx.Screen));
                jitter = false;
                break;
            default:
                p = RefScaling.Scale(t.Point, refSize, ctx.Screen);
                break;
        }

        if (t.Offset != default)
        {
            var off = RefScaling.Scale(t.Offset, refSize, ctx.Screen);
            p = new PointI(p.X + off.X, p.Y + off.Y);
        }

        p = new PointI(Math.Clamp(p.X, 0, Math.Max(0, ctx.Screen.Width - 1)), Math.Clamp(p.Y, 0, Math.Max(0, ctx.Screen.Height - 1)));
        return jitter ? _humanizer.Jitter(p, _scheme.Settings.Humanize, _env.DpScale, ctx.Screen) : p;
    }

    /// <summary>Replaces <c>{expr}</c> with its value; <c>{{</c> and <c>}}</c> are literal braces.</summary>
    private string Interpolate(string text, EvalContext ctx)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('{', StringComparison.Ordinal) < 0)
        {
            return text.Replace("}}", "}", StringComparison.Ordinal);
        }

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '{' && i + 1 < text.Length && text[i + 1] == '{')
            {
                sb.Append('{');
                i++;
            }
            else if (c == '}' && i + 1 < text.Length && text[i + 1] == '}')
            {
                sb.Append('}');
                i++;
            }
            else if (c == '{')
            {
                var end = text.IndexOf('}', i + 1);
                if (end < 0)
                {
                    sb.Append(text, i, text.Length - i);
                    break;
                }

                var value = EvalExpression(text[(i + 1)..end], ctx, ctx.Task.Id);
                sb.Append(value?.AsString ?? "");
                i = end;
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string ActionName(AutomationAction a) => a.GetType().Name.Replace("Action", "", StringComparison.Ordinal);

    // ------------------------------------------------------------------ logging

    private void Emit(LogLevel level, string message, string? taskId)
    {
        Log?.Invoke(this, new EngineLogEntry(_env.Clock.ElapsedMs, level, message, taskId));
        _env.Logger?.Log(level, "[{Device}] {Message}", _env.DeviceLabel, message);
    }

    /// <summary>Emits a line destined for the progress log pane only.</summary>
    private void EmitProgress(string message, string? taskId)
    {
        Log?.Invoke(this, new EngineLogEntry(_env.Clock.ElapsedMs, LogLevel.Information, message, taskId, Progress: true));
        _env.Logger?.Log(LogLevel.Information, "[{Device}] {Message}", _env.DeviceLabel, message);
    }

    /// <summary>Emits a warning at most once every 10 seconds per key.</summary>
    private void WarnOnce(string key, string message, string? taskId)
    {
        var now = _env.Clock.ElapsedMs;
        if (_warnedAt.TryGetValue(key, out var at) && now - at < 10_000)
        {
            return;
        }

        _warnedAt[key] = now;
        Emit(LogLevel.Warning, message, taskId);
    }
}
