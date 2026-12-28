using ClickZen.Core.Automation;
using ClickZen.Core.Geometry;
using ClickZen.Core.Input;
using ClickZen.Core.Recording;
using ClickZen.Core.Tests.Fakes;
using ClickZen.Core.Variables;

namespace ClickZen.Core.Tests.Automation;

public sealed class AutomationEngineTests
{
    private readonly FakeClock _clock = new();
    private readonly FakeFrameSource _frames = new(100, 200);
    private readonly FakeMatcher _matcher = new();
    private readonly RecordingInjector _input;

    public AutomationEngineTests()
    {
        _input = new RecordingInjector(_clock);
        _frames.SetColor(0, 0, 0);
    }

    private static readonly SizeI Device = new(1000, 2000);

    private static Scheme NewScheme(params AutomationTask[] tasks) => new()
    {
        Name = "test",
        RefSize = Device,
        Settings = new SchemeSettings { CheckIntervalMs = 100, DefaultDelayAfterMs = 0, Humanize = HumanizeOptions.None },
        Templates = [new TemplateAsset { Id = "btn", Name = "button", Png = [1], Size = new SizeI(50, 20) }],
        Tasks = tasks.ToList(),
    };

    private AutomationEngine Engine(Scheme s, VariableStore? globals = null,
        Func<string, RecordingDocument?>? recordings = null, List<EngineLogEntry>? logs = null)
    {
        var engine = new AutomationEngine(s, new EngineEnvironment
        {
            Frames = _frames,
            Input = _input,
            Matcher = _matcher,
            ScreenSize = () => Device,
            Clock = _clock,
            Random = new Random(1),
            GlobalVariables = globals,
            ResolveRecording = recordings,
        });
        if (logs is not null)
        {
            engine.Log += (_, e) => logs.Add(e);
        }

        return engine;
    }

    private static AutomationTask Task(string name, ConditionGroup when, params AutomationAction[] then) =>
        Task(name, when, loopWait: true, then);

    private static AutomationTask Task(string name, ConditionGroup when, bool loopWait, params AutomationAction[] then) => new()
    {
        Id = name,
        Name = name,
        CooldownMs = 0,
        Rules = [new Rule { Name = "r", When = when, Then = then.ToList(), LoopWait = loopWait }],
    };

    private static ConditionGroup Image(string id = "btn", bool expectFound = true, GroupLogic logic = GroupLogic.All) =>
        new() { Logic = logic, Conditions = [new ImageCondition { TemplateId = id, ExpectFound = expectFound }] };

    private static ConditionGroup Expr(string e) => new() { Conditions = [new ExpressionCondition { Expression = e }] };

    private static readonly ConditionGroup Always = new();

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Image_match_taps_the_match_centre_in_device_pixels()
    {
        // Frame is 100x200, device 1000x2000 → ×10. Match box (40,60,20,10) centre (50,65) → device (500,650).
        _matcher.Visible["btn"] = new RectI(40, 60, 20, 10);
        var engine = Engine(NewScheme(Task("t", Image(), new TapAction { Target = new Target { Kind = TargetKind.LastMatch } })));

        await engine.RunAsync(Ct, maxRounds: 1);

        var tap = Assert.Single(_input.Calls);
        Assert.Equal(new PointI(500, 650), tap.Point);
        Assert.Equal(EngineState.Stopped, engine.State);
    }

    [Fact]
    public async Task Not_found_does_not_fire()
    {
        var engine = Engine(NewScheme(Task("t", Image(), new TapAction { Target = Target.At(1, 1) })));
        await engine.RunAsync(Ct, maxRounds: 3);
        Assert.Empty(_input.Calls);
    }

    [Fact]
    public async Task Single_condition_with_None_logic_is_negated()
    {
        // 1.x bug: with one condition the logic (NOT) was ignored.
        var engine = Engine(NewScheme(Task("t", Image(logic: GroupLogic.None), new TapAction { Target = Target.At(1, 1) })));
        await engine.RunAsync(Ct, maxRounds: 1);
        Assert.Single(_input.Calls);

        _input.Calls.Clear();
        _matcher.Visible["btn"] = new RectI(0, 0, 10, 10);
        await engine.RunAsync(Ct, maxRounds: 1);
        Assert.Empty(_input.Calls);
    }

    [Fact]
    public async Task Expect_not_found_fires_when_absent()
    {
        var engine = Engine(NewScheme(Task("t", Image(expectFound: false), new KeyAction { KeyCode = KeyCodes.Back })));
        await engine.RunAsync(Ct, maxRounds: 1);
        Assert.Equal("key", Assert.Single(_input.Calls).Kind);
    }

    [Fact]
    public async Task Cooldown_counts_from_end_of_last_run()
    {
        var task = Task("t", Always, new TapAction { Target = Target.At(1, 1) });
        task.CooldownMs = 1000;
        var engine = Engine(NewScheme(task));

        await engine.RunAsync(Ct, maxRounds: 25); // 25 rounds × 100 ms interval ≈ 2.4 s

        Assert.Equal(3, _input.Calls.Count);
        Assert.Equal(new long[] { 0, 1000, 2000 }, _input.Calls.Select(c => c.AtMs));
    }

    [Fact]
    public async Task Higher_priority_runs_first()
    {
        var low = Task("low", Always, new TextAction { Text = "low" });
        var high = Task("high", Always, new TextAction { Text = "high" });
        high.Priority = 5;
        var engine = Engine(NewScheme(low, high));

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal(new[] { "high", "low" }, _input.Calls.Select(c => c.Text));
    }

    [Fact]
    public async Task Later_tasks_see_a_fresh_frame_after_an_input_action()
    {
        // Task A taps; the screen then changes so the button appears. Task B must see it in the same round.
        var a = Task("a", Always, new TapAction { Target = Target.At(1, 1) });
        a.CooldownMs = 60_000;
        var b = Task("b", Image(), new TextAction { Text = "seen" });
        _frames.OnWaitForNewer = f =>
        {
            _matcher.Visible["btn"] = new RectI(0, 0, 10, 10);
            f.SetColor(255, 255, 255);
        };
        var engine = Engine(NewScheme(a, b));

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal(new[] { "tap", "text" }, _input.Calls.Select(c => c.Kind));
    }

    [Fact]
    public async Task Stop_after_match_skips_remaining_rules()
    {
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 0,
            Rules =
            [
                new Rule { Name = "first", When = Always, Then = [new TextAction { Text = "1" }], StopAfterMatch = true },
                new Rule { Name = "second", When = Always, Then = [new TextAction { Text = "2" }] },
            ],
        };
        var engine = Engine(NewScheme(task));
        await engine.RunAsync(Ct, maxRounds: 1);
        Assert.Equal(new[] { "1" }, _input.Calls.Select(c => c.Text));
    }

    [Fact]
    public async Task All_matching_rules_run_without_stop_flag()
    {
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 0,
            Rules =
            [
                new Rule { When = Always, Then = [new TextAction { Text = "1" }], LoopWait = false },
                new Rule { When = Expr("false"), Then = [new TextAction { Text = "x" }], LoopWait = false },
                new Rule { When = Always, Then = [new TextAction { Text = "2" }], LoopWait = false },
            ],
        };
        await Engine(NewScheme(task)).RunAsync(Ct, maxRounds: 1);
        Assert.Equal(new[] { "1", "2" }, _input.Calls.Select(c => c.Text));
    }

    [Fact]
    public async Task Variables_drive_conditions_and_are_typed()
    {
        var scheme = NewScheme(
            Task("count", Expr("count < 3"), new SetVariableAction { Variable = "count", Expression = "count + 1" }),
            Task("done", Expr("count == 3"), new TextAction { Text = "done {count}" }, new StopAction()));
        scheme.Variables.Add(new VariableDefinition { Name = "count", Type = VariableType.Int, Initial = 0 });
        var engine = Engine(scheme);

        await engine.RunAsync(Ct, maxRounds: 100);

        Assert.Equal("done 3", Assert.Single(_input.Calls).Text);
        Assert.True(engine.Rounds <= 4);
    }

    [Fact]
    public async Task Run_limit_caps_executions()
    {
        var task = Task("t", Always, new TapAction { Target = Target.At(1, 1) });
        task.RunLimit = 2;
        await Engine(NewScheme(task)).RunAsync(Ct, maxRounds: 10);
        Assert.Equal(2, _input.Calls.Count);
    }

    [Fact]
    public async Task Stop_task_disables_only_that_task()
    {
        var a = Task("a", Always, new TextAction { Text = "a" }, new StopAction { Scope = StopScope.Task });
        var b = Task("b", Always, new TextAction { Text = "b" });
        await Engine(NewScheme(a, b)).RunAsync(Ct, maxRounds: 3);
        Assert.Equal(new[] { "a", "b", "b", "b" }, _input.Calls.Select(c => c.Text));
    }

    [Fact]
    public async Task Random_branch_runs_exactly_one_branch()
    {
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 0,
            Rules =
            [
                new Rule
                {
                    When = Always, Pick = RulePick.RandomOne,
                    Branches =
                    [
                        new ActionBranch { Weight = 1, Actions = [new TextAction { Text = "a" }] },
                        new ActionBranch { Weight = 0, Actions = [new TextAction { Text = "never" }] },
                        new ActionBranch { Weight = 1, Actions = [new TextAction { Text = "b" }] },
                    ],
                },
            ],
        };
        await Engine(NewScheme(task)).RunAsync(Ct, maxRounds: 200);

        Assert.Equal(200, _input.Calls.Count);
        Assert.DoesNotContain(_input.Calls, c => c.Text == "never");
        Assert.Contains(_input.Calls, c => c.Text == "a");
        Assert.Contains(_input.Calls, c => c.Text == "b");
    }

    [Fact]
    public async Task Coordinates_are_rescaled_from_ref_size()
    {
        var scheme = NewScheme(Task("t", Always, new TapAction { Target = Target.At(500, 1000) }));
        scheme.RefSize = new SizeI(2000, 4000);
        await Engine(scheme).RunAsync(Ct, maxRounds: 1);
        Assert.Equal(new PointI(250, 500), _input.Calls[0].Point);
    }

    [Fact]
    public async Task Search_area_is_converted_to_frame_pixels()
    {
        var cond = new ImageCondition { TemplateId = "btn", Area = new RectI(100, 200, 300, 400) };
        var scheme = NewScheme(Task("t", new ConditionGroup { Conditions = [cond] }, loopWait: false, new TapAction()));
        await Engine(scheme).RunAsync(Ct, maxRounds: 1);

        var call = Assert.Single(_matcher.Calls);
        Assert.Equal(new RectI(10, 20, 30, 40), call.Area);
        Assert.Equal(0.1, call.Scale, 6);
    }

    [Fact]
    public async Task Color_condition_checks_pixel_with_tolerance()
    {
        _frames.SetColor(200, 100, 50);
        var hit = new ColorCondition { Point = new PointI(500, 500), Color = "#C86432", Tolerance = 5 };
        var miss = new ColorCondition { Point = new PointI(500, 500), Color = "#000000", Tolerance = 5 };
        var scheme = NewScheme(
            Task("hit", new ConditionGroup { Conditions = [hit] }, new TextAction { Text = "hit" }),
            Task("miss", new ConditionGroup { Conditions = [miss] }, new TextAction { Text = "miss" }));
        await Engine(scheme).RunAsync(Ct, maxRounds: 1);
        Assert.Equal(new[] { "hit" }, _input.Calls.Select(c => c.Text));
    }

    [Fact]
    public async Task Nested_groups_combine()
    {
        // All( expr true, Any( false, true ) ) → fires
        var g = new ConditionGroup
        {
            Logic = GroupLogic.All,
            Conditions = [new ExpressionCondition { Expression = "1 == 1" }],
            Groups = [new ConditionGroup { Logic = GroupLogic.Any, Conditions = [new ExpressionCondition { Expression = "false" }, new ExpressionCondition { Expression = "true" }] }],
        };
        var emptyAny = new ConditionGroup { Logic = GroupLogic.Any };
        var scheme = NewScheme(Task("nested", g, new TextAction { Text = "n" }), Task("emptyAny", emptyAny, new TextAction { Text = "e" }));
        await Engine(scheme).RunAsync(Ct, maxRounds: 1);
        Assert.Equal(new[] { "n" }, _input.Calls.Select(c => c.Text));
    }

    [Fact]
    public async Task Global_variables_are_shared_between_engines()
    {
        var globals = new VariableStore();
        var scheme = NewScheme(Task("inc", Always, new SetVariableAction { Variable = "shared", Expression = "shared + 1" }));
        scheme.Variables.Add(new VariableDefinition { Name = "shared", Scope = VariableScope.Global, Type = VariableType.Int });

        await Engine(scheme, globals).RunAsync(Ct, maxRounds: 2);
        await Engine(scheme, globals).RunAsync(Ct, maxRounds: 3);

        Assert.Equal(5, globals.Get("shared").AsInt);
    }

    [Fact]
    public async Task Clear_on_stop_resets_scheme_variables()
    {
        var scheme = NewScheme(Task("set", Always, new SetVariableAction { Variable = "x", Expression = "42" }));
        var engine = Engine(scheme);
        await engine.RunAsync(Ct, maxRounds: 1);
        Assert.False(engine.Variables.Contains("x"));

        scheme.Settings.ClearVariablesOnStop = false;
        var engine2 = Engine(scheme);
        await engine2.RunAsync(Ct, maxRounds: 1);
        Assert.Equal(42, engine2.Variables.Get("x").AsInt);
    }

    [Fact]
    public async Task Failing_action_is_logged_and_does_not_stop_the_scheme()
    {
        var scheme = NewScheme(Task("t", Always, new SetVariableAction { Variable = "x", Expression = "1 // 0" }, new TextAction { Text = "after" }));
        var engine = Engine(scheme);
        var logs = new List<EngineLogEntry>();
        engine.Log += (_, e) => logs.Add(e);

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal("after", Assert.Single(_input.Calls).Text);
        Assert.Contains(logs, l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning && l.Message.Contains("Division", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancellation_stops_promptly_inside_a_wait()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var scheme = NewScheme(Task("t", Always, new WaitAction { MinMs = 60_000 }));
        var engine = Engine(scheme);
        engine.TaskFired += (_, _) => cts.Cancel();

        await engine.RunAsync(cts.Token);

        Assert.Equal(EngineState.Stopped, engine.State);
        Assert.True(_clock.ElapsedMs < 60_000);
    }

    [Fact]
    public async Task Play_recording_action_uses_resolver()
    {
        var rec = new RecordingDocument
        {
            ScreenSize = Device,
            Gestures = [Gesture.KeyPress(0, KeyCodes.Home)],
        };
        var scheme = NewScheme(Task("t", Always, new PlayRecordingAction { Recording = "intro" }));
        await Engine(scheme, recordings: id => id == "intro" ? rec : null).RunAsync(Ct, maxRounds: 1);
        Assert.Equal(KeyCodes.Home, Assert.Single(_input.Calls).KeyCode);
    }

    [Fact]
    public async Task Text_interpolation_evaluates_expressions_and_escapes()
    {
        var scheme = NewScheme(Task("t", Always, new TextAction { Text = "{{n}} = {1 + 2}" }));
        await Engine(scheme).RunAsync(Ct, maxRounds: 1);
        Assert.Equal("{n} = 3", _input.Calls[0].Text);
    }

    // ------------------------------------------------------------------ screen orientation

    /// <summary>An engine whose device screen follows the frames' orientation (like a real device), 10 px per frame px.</summary>
    private AutomationEngine RotatingEngine(Scheme s, List<EngineLogEntry>? logs = null)
    {
        var engine = new AutomationEngine(s, new EngineEnvironment
        {
            Frames = _frames,
            Input = _input,
            Matcher = _matcher,
            ScreenSize = () => new SizeI(_frames.Size.Width * 10, _frames.Size.Height * 10),
            Clock = _clock,
            Random = new Random(1),
        });
        if (logs is not null)
        {
            engine.Log += (_, e) => logs.Add(e);
        }

        return engine;
    }

    [Fact]
    public async Task Tasks_of_the_other_orientation_are_skipped_without_cooldown_or_run_count()
    {
        // Scheme authored in portrait (1000x2000); the screen is landscape.
        _frames.Rotate();
        var portraitTask = Task("portrait", Always, new TapAction { Target = Target.At(100, 200) });
        portraitTask.CooldownMs = 5000;
        var engine = RotatingEngine(NewScheme(portraitTask));

        await engine.RunAsync(Ct, maxRounds: 3);
        Assert.Empty(_input.Calls);
        Assert.Equal(0, engine.Runtime["portrait"].RunCount);

        // Back to portrait: it runs at once (the skipped rounds did not start a cooldown).
        _frames.Rotate();
        await engine.RunRoundAsync(Ct);
        Assert.Equal(new PointI(100, 200), Assert.Single(_input.Calls).Point);
    }

    [Fact]
    public async Task Landscape_task_uses_the_transposed_reference_on_any_landscape_screen()
    {
        // Scheme RefSize 1000x2000 (portrait); a landscape task authored at 2000x1000 runs on a 4000x2000 screen.
        _frames.Rotate(); // 200x100 frames → 2000x1000 screen
        var task = Task("land", Always, new TapAction { Target = Target.At(1500, 250) });
        task.Orientation = TaskOrientation.Landscape;
        var engine = new AutomationEngine(NewScheme(task), new EngineEnvironment
        {
            Frames = _frames,
            Input = _input,
            Matcher = _matcher,
            ScreenSize = () => new SizeI(4000, 2000),
            Clock = _clock,
            Random = new Random(1),
        });

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal(new PointI(3000, 500), Assert.Single(_input.Calls).Point);
    }

    [Fact]
    public async Task Tasks_without_coordinates_run_in_both_orientations()
    {
        var engine = RotatingEngine(NewScheme(Task("key", Always, new KeyAction { KeyCode = KeyCodes.Back })));

        await engine.RunRoundAsync(Ct);
        _frames.Rotate();
        await engine.RunRoundAsync(Ct);

        Assert.Equal(2, _input.Calls.Count(c => c.Kind == "key"));
    }

    [Fact]
    public async Task Image_search_on_the_other_orientation_uses_the_transposed_reference_scale()
    {
        // Template cut at the portrait reference (1000x2000) for 100x200 frames → scale 0.1, also on landscape frames.
        _frames.Rotate();
        var task = Task("img", Image(), loopWait: false, new TapAction { Target = new Target { Kind = TargetKind.LastMatch } });
        task.Orientation = TaskOrientation.Landscape;
        await RotatingEngine(NewScheme(task)).RunAsync(Ct, maxRounds: 1);

        var call = Assert.Single(_matcher.Calls);
        Assert.Equal(0.1, call.Scale, 6);
        Assert.Equal(new RectI(0, 0, 200, 100), call.Area);
    }

    [Fact]
    public async Task Skipped_tasks_are_logged_once_per_orientation_change()
    {
        var logs = new List<EngineLogEntry>();
        var portrait = Task("Portrait task", Always, new TapAction { Target = Target.At(100, 200) });
        var both = Task("Both", Always, new KeyAction());
        both.CooldownMs = 0;
        var engine = RotatingEngine(NewScheme(portrait, both), logs);

        _frames.Rotate();
        await engine.RunAsync(Ct, maxRounds: 4);
        bool Skip(EngineLogEntry l) => l.Message.Contains("skipping", StringComparison.Ordinal);
        var skip = Assert.Single(logs, Skip);
        Assert.Contains("Portrait task", skip.Message, StringComparison.Ordinal);
        Assert.Contains("landscape", skip.Message, StringComparison.Ordinal);

        // Turning back to portrait skips nothing; turning to landscape again logs again.
        logs.Clear();
        _frames.Rotate();
        await engine.RunRoundAsync(Ct);
        Assert.DoesNotContain(logs, Skip);
        _frames.Rotate();
        await engine.RunRoundAsync(Ct);
        Assert.Single(logs, Skip);
    }

    [Fact]
    public async Task A_rotation_caused_by_an_action_stops_the_remaining_rules_of_the_task()
    {
        // First rule taps (the screen turns to landscape), second rule would tap a portrait coordinate.
        var task = new AutomationTask
        {
            Id = "t",
            Name = "t",
            CooldownMs = 0,
            Rules =
            [
                new Rule { Name = "open", Then = [new TapAction { Target = Target.At(100, 200) }] },
                new Rule { Name = "next", Then = [new TapAction { Target = Target.At(300, 400) }] },
            ],
        };
        _frames.OnWaitForNewer = f => f.Rotate();
        var engine = RotatingEngine(NewScheme(task));

        await engine.RunRoundAsync(Ct);

        Assert.Equal(new PointI(100, 200), Assert.Single(_input.Calls).Point);
        Assert.Equal(1, engine.Runtime["t"].RunCount);
    }

    [Fact]
    public async Task Screen_size_follows_the_frame_orientation_right_after_a_rotation()
    {
        // The device still reports portrait while the newest frame is already landscape: no stretched taps.
        _frames.Rotate();
        var task = Task("t", Always, new TapAction { Target = Target.At(1500, 250) });
        task.Orientation = TaskOrientation.Landscape;
        var engine = new AutomationEngine(NewScheme(task), new EngineEnvironment
        {
            Frames = _frames,
            Input = _input,
            Matcher = _matcher,
            ScreenSize = () => Device, // 1000x2000, stale
            Clock = _clock,
            Random = new Random(1),
        });

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal(new PointI(1500, 250), Assert.Single(_input.Calls).Point);
    }

    [Fact]
    public async Task Loop_wait_rule_waits_for_its_condition_before_running_later_rules()
    {
        // The first rule waits until the button appears; the second rule then runs in the same round.
        var matcher = new DelayedMatcher(2, new RectI(10, 20, 30, 40));
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 0,
            Rules =
            [
                new Rule { Name = "wait", When = Image(), Then = [new TextAction { Text = "1" }] },
                new Rule { Name = "next", When = Expr("false"), Then = [new TextAction { Text = "2" }], LoopWait = false },
            ],
        };
        var engine = new AutomationEngine(NewScheme(task), new EngineEnvironment
        {
            Frames = _frames,
            Input = _input,
            Matcher = matcher,
            ScreenSize = () => Device,
            Clock = _clock,
            Random = new Random(1),
        });

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal("1", Assert.Single(_input.Calls).Text);
        Assert.Equal(2, matcher.Calls);
    }

    /// <summary>Matcher that only starts finding the template after a given number of calls.</summary>
    private sealed class DelayedMatcher(int visibleAfterCalls, RectI where) : IImageMatcher
    {
        public int Calls { get; private set; }

        public MatchResult Match(Frame frame, RectI searchArea, TemplateAsset template, double templateScale, ImageCondition options)
        {
            Calls++;
            return Calls >= visibleAfterCalls
                ? new MatchResult(true, 0.97, where)
                : MatchResult.NotFound(0.2);
        }

        public void ClearCache() { }
    }

    [Fact]
    public async Task Loop_wait_rule_timeout_is_per_rule_and_stops_remaining_rules()
    {
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 0,
            Rules =
            [
                new Rule { Name = "wait", When = Image(), Then = [new TextAction { Text = "1" }], LoopWaitTimeoutMs = 1000 },
                new Rule { Name = "next", When = Always, Then = [new TextAction { Text = "2" }] },
            ],
        };

        await Engine(NewScheme(task)).RunAsync(Ct, maxRounds: 1);

        Assert.Empty(_input.Calls);
        Assert.InRange(_clock.ElapsedMs, 1000, 1999);
    }

    [Fact]
    public async Task Precondition_loop_wait_polls_until_it_holds_before_running_rules()
    {
        var matcher = new DelayedMatcher(2, new RectI(10, 20, 30, 40));
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 0,
            Precondition = Image(),
            Rules = [new Rule { Name = "r", When = Always, Then = [new TextAction { Text = "ok" }] }],
        };
        var engine = new AutomationEngine(NewScheme(task), new EngineEnvironment
        {
            Frames = _frames,
            Input = _input,
            Matcher = matcher,
            ScreenSize = () => Device,
            Clock = _clock,
            Random = new Random(1),
        });

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal(2, matcher.Calls);
        Assert.Equal("ok", Assert.Single(_input.Calls).Text);
    }

    [Fact]
    public async Task Precondition_and_rule_conditions_log_their_results()
    {
        var logs = new List<EngineLogEntry>();
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 0,
            Precondition = Expr("true"),
            Rules = [new Rule { Name = "r", When = Expr("false"), Then = [new TextAction { Text = "x" }], LoopWait = false }],
        };
        var engine = Engine(NewScheme(task));
        engine.Log += (_, e) => logs.Add(e);

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Contains(logs, e => e.Message.Contains("t: precondition [All] = True"));
        Assert.Contains(logs, e => e.Message.Contains("t / r [All] = False"));
        Assert.Contains(logs, e => e.Message.Contains("condition expression(false) = False"));
    }

    [Fact]
    public async Task Runs_per_round_repeats_task_five_times_before_next_task()
    {
        // B has higher priority and runs 5 times in the same round; C only sees the result afterwards.
        var b = new AutomationTask
        {
            Id = "B", Name = "B", CooldownMs = 0, Priority = 10, RunsPerRound = 5,
            Rules = [new Rule
            {
                Name = "r", When = Expr("$task.runs < 5"), LoopWait = false,
                Then =
                [
                    new SetVariableAction { Variable = "b_done", Expression = "b_done + 1" },
                    new TextAction { Text = "B" },
                ],
            }],
        };
        var c = new AutomationTask
        {
            Id = "C", Name = "C", CooldownMs = 0, Priority = 0,
            Rules = [new Rule { Name = "r", When = Expr("b_done >= 5"), Then = [new TextAction { Text = "C" }], LoopWait = false }],
        };
        var engine = Engine(NewScheme(c, b));

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal(["B", "B", "B", "B", "B", "C"], _input.Calls.Select(x => x.Text ?? "").ToArray());
        Assert.Equal(5, engine.Runtime["B"].RunCount);
        Assert.Equal(1, engine.Runtime["C"].RunCount);
        Assert.Equal(1, engine.Rounds);
    }

    [Fact]
    public async Task Runs_per_round_stops_repeats_on_run_limit_or_stop_task()
    {
        var limited = new AutomationTask
        {
            Id = "L", Name = "L", CooldownMs = 0, RunsPerRound = 5, RunLimit = 3,
            Rules = [new Rule { Name = "r", When = Always, Then = [new TextAction { Text = "L" }], LoopWait = false }],
        };
        var stopped = new AutomationTask
        {
            Id = "S", Name = "S", CooldownMs = 0, RunsPerRound = 5, Priority = -1,
            Rules = [new Rule
            {
                Name = "r", When = Always, LoopWait = false,
                Then = [new TextAction { Text = "S" }, new StopAction { Scope = StopScope.Task }],
            }],
        };
        var engine = Engine(NewScheme(limited, stopped));

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal(["L", "L", "L", "S"], _input.Calls.Select(x => x.Text ?? "").ToArray());
        Assert.Equal(3, engine.Runtime["L"].RunCount);
        Assert.Equal(1, engine.Runtime["S"].RunCount);
    }

    [Fact]
    public async Task Runs_per_round_ignores_cooldown_between_repeats()
    {
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 1000, RunsPerRound = 3,
            Rules = [new Rule { Name = "r", When = Always, Then = [new SetVariableAction { Variable = "x", Expression = "x + 1" }], LoopWait = false }],
        };
        var engine = Engine(NewScheme(task));

        await engine.RunAsync(Ct, maxRounds: 1);

        Assert.Equal(3, engine.Runtime["t"].RunCount);
    }

    [Fact]
    public async Task Runs_per_round_zero_runs_once_and_stop_after_match_keeps_repeating()
    {
        var task = new AutomationTask
        {
            Id = "t", Name = "t", CooldownMs = 0, RunsPerRound = 0,
            Rules = [new Rule { Name = "r", When = Always, Then = [new TextAction { Text = "x" }], LoopWait = false, StopAfterMatch = true }],
        };
        await Engine(NewScheme(task)).RunAsync(Ct, maxRounds: 1);
        Assert.Single(_input.Calls);

        task.RunsPerRound = 2;
        _input.Calls.Clear();
        await Engine(NewScheme(task)).RunAsync(Ct, maxRounds: 1);
        Assert.Equal(["x", "x"], _input.Calls.Select(x => x.Text ?? "").ToArray());
    }

    // ------------------------------------------------------------------ image match target

    private static Target ImageTarget(string id = "btn", bool loopWait = true, int timeoutMs = 30_000) => new()
    {
        Kind = TargetKind.ImageMatch,
        Match = new ImageCondition { TemplateId = id, ExpectFound = true },
        LoopWait = loopWait,
        LoopWaitTimeoutMs = timeoutMs,
    };

    [Fact]
    public async Task Image_match_target_taps_the_match_centre_in_device_pixels()
    {
        _matcher.Visible["btn"] = new RectI(10, 20, 20, 10); // centre (20,25) → device (200,250)
        var task = Task("t", Always, new TapAction { Target = ImageTarget() });

        await Engine(NewScheme(task)).RunAsync(Ct, maxRounds: 1);

        var tap = Assert.Single(_input.Calls, c => c.Kind == "tap");
        Assert.Equal(new PointI(200, 250), tap.Point);
    }

    [Fact]
    public async Task Image_match_target_loop_waits_until_the_image_appears()
    {
        var retries = 0;
        _clock.OnDelay = () =>
        {
            if (++retries >= 2)
            {
                _matcher.Visible["btn"] = new RectI(10, 20, 20, 10); // device (200,250)
            }
        };
        var logs = new List<EngineLogEntry>();
        var task = Task("t", Always, new TapAction { Target = ImageTarget(timeoutMs: 1000) });

        await Engine(NewScheme(task), logs: logs).RunAsync(Ct, maxRounds: 1);

        var tap = Assert.Single(_input.Calls, c => c.Kind == "tap");
        Assert.Equal(new PointI(200, 250), tap.Point);
        Assert.Equal(2, retries);
        Assert.DoesNotContain(logs, l => l.Message.Contains("timed out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Image_match_target_skips_after_loop_wait_timeout()
    {
        var logs = new List<EngineLogEntry>();
        var task = Task("t", Always, new TapAction { Target = ImageTarget(timeoutMs: 400) });

        await Engine(NewScheme(task), logs: logs).RunAsync(Ct, maxRounds: 1);

        Assert.DoesNotContain(_input.Calls, c => c.Kind == "tap");
        Assert.Contains(logs, l => l.Message.Contains("timed out", StringComparison.Ordinal));
        Assert.True(_clock.ElapsedMs >= 400);
    }

    [Fact]
    public async Task Image_match_target_without_loop_wait_skips_immediately()
    {
        var logs = new List<EngineLogEntry>();
        var task = Task("t", Always, new TapAction { Target = ImageTarget(loopWait: false, timeoutMs: 1000) });

        await Engine(NewScheme(task), logs: logs).RunAsync(Ct, maxRounds: 1);

        Assert.Empty(_input.Calls);
        Assert.Contains(logs, l => l.Message.Contains("not found", StringComparison.Ordinal));
        Assert.Equal(0, _clock.ElapsedMs);
    }

    [Fact]
    public async Task Image_match_target_applies_to_long_press_and_swipe_endpoints_independently()
    {
        var scheme = NewScheme(Task("t", Always,
            new LongPressAction { Target = ImageTarget(), DurationMs = 800 },
            new SwipeAction { From = Target.At(10, 10), To = ImageTarget("btn2"), DurationMs = 300 }));
        scheme.Templates.Add(new TemplateAsset { Id = "btn2", Name = "other", Png = [1], Size = new SizeI(50, 20) });
        _matcher.Visible["btn"] = new RectI(10, 20, 20, 10);   // device (200,250)
        _matcher.Visible["btn2"] = new RectI(60, 30, 20, 10);  // device (700,350)

        await Engine(scheme).RunAsync(Ct, maxRounds: 1);

        var press = Assert.Single(_input.Calls, c => c.Kind == "tap");
        Assert.Equal(new PointI(200, 250), press.Point);
        Assert.True(press.DurationMs >= 800);
        var swipe = Assert.Single(_input.Calls, c => c.Kind == "stroke");
        Assert.Equal(new PointI(10, 10), swipe.Strokes![0][0].Position.Round());
        Assert.Equal(new PointI(700, 350), swipe.Strokes![0][^1].Position.Round());
    }

    [Fact]
    public async Task Swipe_with_two_image_match_targets_uses_each_match()
    {
        var scheme = NewScheme(Task("t", Always,
            new SwipeAction { From = ImageTarget("btn"), To = ImageTarget("btn2"), DurationMs = 300 }));
        scheme.Templates.Add(new TemplateAsset { Id = "btn2", Name = "other", Png = [1], Size = new SizeI(50, 20) });
        _matcher.Visible["btn"] = new RectI(10, 20, 20, 10);   // device (200,250)
        _matcher.Visible["btn2"] = new RectI(60, 30, 20, 10);  // device (700,350)

        await Engine(scheme).RunAsync(Ct, maxRounds: 1);

        var swipe = Assert.Single(_input.Calls, c => c.Kind == "stroke");
        Assert.Equal(new PointI(200, 250), swipe.Strokes![0][0].Position.Round());
        Assert.Equal(new PointI(700, 350), swipe.Strokes![0][^1].Position.Round());
    }

    [Fact]
    public async Task Condition_logs_are_emitted_only_when_results_change()
    {
        var logs = new List<EngineLogEntry>();
        var retries = 0;
        _clock.OnDelay = () =>
        {
            if (++retries >= 3)
            {
                _matcher.Visible["btn"] = new RectI(10, 20, 20, 10);
            }
        };
        var task = new AutomationTask
        {
            Id = "login",
            Name = "登录",
            CooldownMs = 0,
            Precondition = Image(),
            PreconditionLoopWait = true,
            PreconditionLoopWaitTimeoutMs = 1000,
            Rules = [new Rule { Name = "r", When = Always, Then = [new TapAction { Target = Target.At(1, 1) }] }],
        };

        await Engine(NewScheme(task), logs: logs).RunAsync(Ct, maxRounds: 1);

        var groupLogs = logs.Where(l => l.Message.StartsWith("登录: precondition [All] =", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, groupLogs.Length);
        Assert.EndsWith("= False", groupLogs[0].Message);
        Assert.EndsWith("= True", groupLogs[1].Message);

        var conditionLogs = logs.Where(l => l.Message.Contains("condition image(", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, conditionLogs.Length);
        Assert.EndsWith("= False", conditionLogs[0].Message);
        Assert.EndsWith("= True", conditionLogs[1].Message);
    }

    [Fact]
    public async Task Log_action_with_progress_flag_emits_only_to_progress_log()
    {
        var logs = new List<EngineLogEntry>();
        var globals = new VariableStore();
        globals.Declare("account_index", VariableType.Int, 3);
        globals.Declare("account_total", VariableType.Int, 10);
        var task = Task("t", Always, new LogAction { Message = "账号 {account_index}/{account_total}", Progress = true });

        await Engine(NewScheme(task), globals: globals, logs: logs).RunAsync(Ct, maxRounds: 1);

        var progress = Assert.Single(logs, l => l.Progress);
        Assert.Equal("t: 账号 3/10", progress.Message);
        Assert.DoesNotContain(logs, l => !l.Progress && l.Message.Contains("账号", StringComparison.Ordinal));
    }
}
