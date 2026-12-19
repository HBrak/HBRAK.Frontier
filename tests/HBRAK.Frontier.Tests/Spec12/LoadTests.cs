using HBRAK.Frontier.Automation.Trees;
using HBRAK.Frontier.Tests.Support;
using Xunit;

namespace HBRAK.Frontier.Tests.Spec12;

/// <summary>Spec 12 acceptance criteria 6, 7, 8 and rule 4 (loading checks), rule 6 (no scripts in YAML).</summary>
public sealed class LoadTests
{
    private static TreeProbe Probe()
    {
        var p = new TreeProbe().Ok("a").Ok("b").Flag("yes", true);
        p.Blocks.Action("pause", "waits", (_, _, _) => Task.FromResult(new ActionResult(true)),
            new ParamSpec("wait", ParamType.Duration, true, null, "how long"), new ParamSpec("label", ParamType.Text, false, "none", "a label"));
        return p;
    }

    private static TreeLoadResult Load(TreeProbe p, string yaml) => TreeLoader.Load(yaml, "test.yaml", p.Blocks);

    private const string Good = """
        version: 1
        id: example
        root:
          id: main
          type: sequence
          comment: the whole thing
          children:
            - { id: has-power, type: condition, name: yes }
            - id: try-start
              type: timeout
              params: { seconds: 30 }
              children:
                - { id: start, type: action, name: a, comment: starts it }
        layout: { main: { x: 1, y: 2 } }
        """;

    [Fact]
    public void S12_R4_a_correct_file_loads_without_errors()
    {
        var r = Load(Probe(), Good);
        Assert.Empty(r.Errors);
        Assert.NotNull(r.Tree);
    }

    // ---------------------------------------------------------------- AC6

    [Fact]
    public void S12_AC6_a_file_with_three_mistakes_gives_three_errors_with_node_ids_and_lines()
    {
        const string yaml = """
            version: 1
            id: broken
            root:
              id: main
              type: sequence
              children:
                - { id: first, type: action, name: no-such-block }
                - id: second
                  type: timeout
                  children:
                    - { id: inside, type: action, name: a }
                - { id: third, type: invert, children: [ { id: x1, type: action, name: a }, { id: x2, type: action, name: b } ] }
            """;
        var r = Load(Probe(), yaml);
        Assert.Null(r.Tree);
        Assert.True(r.Errors.Count >= 3, string.Join(" | ", r.Errors));
        Assert.Contains(r.Errors, e => e.Contains("first") && e.Contains("7"));      // unknown block, line 7
        Assert.Contains(r.Errors, e => e.Contains("second") && e.Contains("8"));     // timeout without seconds, line 8
        Assert.Contains(r.Errors, e => e.Contains("third") && e.Contains("12"));     // invert with two children, line 12
    }

    [Fact]
    public void S12_R4_all_errors_are_reported_not_just_the_first()
    {
        const string yaml = "version: 1\nid: t\nroot:\n  id: main\n  type: sequence\n  children:\n    - { id: a, type: action, name: ghost-one }\n    - { id: b, type: action, name: ghost-two }\n";
        var r = Load(Probe(), yaml);
        Assert.Contains(r.Errors, e => e.Contains("a") && e.Contains("ghost-one"));
        Assert.Contains(r.Errors, e => e.Contains("b") && e.Contains("ghost-two"));
    }

    [Fact]
    public void S12_R4_duplicate_node_ids_are_an_error()
    {
        const string yaml = "version: 1\nid: t\nroot:\n  id: same\n  type: sequence\n  children:\n    - { id: same, type: action, name: a }\n";
        var r = Load(Probe(), yaml);
        Assert.Null(r.Tree);
        Assert.Contains(r.Errors, e => e.Contains("same"));
    }

    [Theory]
    [InlineData("Upper")]
    [InlineData("with space")]
    [InlineData("under_score")]
    public void S12_R4_node_ids_must_match_lowercase_letters_digits_and_dashes(string id)
    {
        var yaml = "version: 1\nid: t\nroot: { id: \"" + id + "\", type: action, name: a }\n";
        var r = Load(Probe(), yaml);
        Assert.Null(r.Tree);
        Assert.NotEmpty(r.Errors);
    }

    [Fact]
    public void S12_R4_an_unknown_key_is_an_error()
    {
        var r = Load(Probe(), "version: 1\nid: t\nroot: { id: a, type: action, name: a, speed: fast }\n");
        Assert.Null(r.Tree);
        Assert.Contains(r.Errors, e => e.Contains("speed"));
    }

    [Fact]
    public void S12_R4_an_unknown_node_type_is_an_error()
    {
        var r = Load(Probe(), "version: 1\nid: t\nroot: { id: a, type: parallel, children: [ { id: b, type: action, name: a } ] }\n");
        Assert.Null(r.Tree);
        Assert.Contains(r.Errors, e => e.Contains("parallel") || e.Contains("a"));
    }

    [Theory]
    [InlineData("sequence", 0)]
    [InlineData("selector", 0)]
    [InlineData("guarded_sequence", 1)]
    [InlineData("invert", 2)]
    [InlineData("retry", 0)]
    [InlineData("repeat_until", 2)]
    [InlineData("timeout", 2)]
    [InlineData("always_after", 1)]
    [InlineData("always_after", 3)]
    public void S12_R4_wrong_child_counts_are_errors(string type, int children)
    {
        var kids = string.Join(", ", Enumerable.Range(0, children).Select(i => "{ id: k" + i + ", type: action, name: a }"));
        var prm = type switch { "retry" => "params: { times: 2, delay: 1 }, ", "timeout" => "params: { seconds: 5 }, ", "repeat_until" => "params: { condition: yes, delay: 1 }, ", _ => "" };
        var r = Load(Probe(), "version: 1\nid: t\nroot: { id: n, type: " + type + ", " + prm + "children: [" + kids + "] }\n");
        Assert.Null(r.Tree);
        Assert.Contains(r.Errors, e => e.Contains("n"));
    }

    [Fact]
    public void S12_R4_an_action_or_condition_with_children_is_an_error()
    {
        var r = Load(Probe(), "version: 1\nid: t\nroot: { id: n, type: action, name: a, children: [ { id: k, type: action, name: a } ] }\n");
        Assert.Null(r.Tree);
    }

    [Fact]
    public void S12_R4_an_action_used_as_a_condition_and_vice_versa_is_an_error()
    {
        var p = Probe();
        Assert.Null(Load(p, "version: 1\nid: t\nroot: { id: n, type: condition, name: a }\n").Tree);
        Assert.Null(Load(p, "version: 1\nid: t\nroot: { id: n, type: action, name: yes }\n").Tree);
    }

    [Fact]
    public void S12_R4_a_missing_required_param_and_a_wrongly_typed_param_are_errors()
    {
        var p = Probe();
        var missing = Load(p, "version: 1\nid: t\nroot: { id: n, type: action, name: pause }\n");
        Assert.Null(missing.Tree);
        Assert.Contains(missing.Errors, e => e.Contains("wait"));
        var wrong = Load(p, "version: 1\nid: t\nroot: { id: n, type: timeout, params: { seconds: soon }, children: [ { id: k, type: action, name: a } ] }\n");
        Assert.Null(wrong.Tree);
        Assert.Contains(wrong.Errors, e => e.Contains("seconds"));
    }

    [Fact]
    public void S12_R4_an_unknown_param_is_an_error()
    {
        var r = Load(Probe(), "version: 1\nid: t\nroot: { id: n, type: action, name: pause, params: { wait: 5, colour: red } }\n");
        Assert.Null(r.Tree);
        Assert.Contains(r.Errors, e => e.Contains("colour"));
    }

    [Theory]
    [InlineData("version: 2\nid: t\nroot: { id: n, type: action, name: a }\n")]
    [InlineData("id: t\nroot: { id: n, type: action, name: a }\n")]
    [InlineData("version: 1\nid: t\n")]
    [InlineData("this is: [not valid\n")]
    public void S12_R4_structure_errors_give_errors_and_no_tree_and_never_throw(string yaml)
    {
        TreeLoadResult? r = null;
        Assert.Null(Record.Exception(() => r = Load(Probe(), yaml)));
        Assert.Null(r!.Tree);
        Assert.NotEmpty(r.Errors);
    }

    [Fact]
    public void S12_R6_expressions_are_not_evaluated_in_yaml()
    {
        var r = Load(Probe(), "version: 1\nid: t\nroot: { id: n, type: condition, name: \"yes and no\" }\n");
        Assert.Null(r.Tree);
    }

    // ---------------------------------------------------------------- param values reach the block

    [Theory]
    [InlineData("30", 30)]
    [InlineData("2m", 120)]
    [InlineData("1.5", 1.5)]
    public async Task S12_R4_durations_are_seconds_or_text_like_2m(string text, double seconds)
    {
        var p = new TreeProbe();
        TimeSpan? seen = null;
        p.Blocks.Action("pause", "waits", (_, args, _) => { seen = args.Get<TimeSpan>("wait"); return Task.FromResult(new ActionResult(true)); },
            new ParamSpec("wait", ParamType.Duration, true, null, "how long"));
        var r = Load(p, "version: 1\nid: t\nroot: { id: n, type: action, name: pause, params: { wait: " + text + " } }\n");
        Assert.Empty(r.Errors);
        var runner = new TreeRunner(r.Tree!, new TreeContext { Time = p.Time, Services = new EmptyServices(), Blackboard = p.Blackboard, Trace = _ => { } });
        Assert.Equal(NodeStatus.Success, await p.Drive(runner));
        Assert.Equal(TimeSpan.FromSeconds(seconds), seen);
    }

    [Fact]
    public async Task S12_R4_param_values_are_typed_and_defaults_apply()
    {
        var p = new TreeProbe();
        (string s, int i, bool b, double d, int dflt)? seen = null;
        p.Blocks.Action("typed", "typed", (_, a, _) => { seen = (a.Get<string>("s"), a.Get<int>("i"), a.Get<bool>("b"), a.Get<double>("d"), a.Get<int>("dflt")); return Task.FromResult(new ActionResult(true)); },
            new ParamSpec("s", ParamType.Text, true, null, ""), new ParamSpec("i", ParamType.Integer, true, null, ""), new ParamSpec("b", ParamType.Boolean, true, null, ""),
            new ParamSpec("d", ParamType.Number, true, null, ""), new ParamSpec("dflt", ParamType.Integer, false, 7, ""));
        var r = Load(p, "version: 1\nid: t\nroot: { id: n, type: action, name: typed, params: { s: hello, i: 4, b: true, d: 2.5 } }\n");
        Assert.Empty(r.Errors);
        var runner = new TreeRunner(r.Tree!, new TreeContext { Time = p.Time, Services = new EmptyServices(), Blackboard = p.Blackboard, Trace = _ => { } });
        Assert.Equal(NodeStatus.Success, await p.Drive(runner));
        Assert.Equal(("hello", 4, true, 2.5, 7), seen);
    }

    // ---------------------------------------------------------------- AC7 (the writer's name is not in the spec: TreeWriter.ToYaml is a guess)

    [Fact]
    public void S12_AC7_loading_writing_and_loading_again_gives_an_equal_tree_with_layout_and_comments_kept()
    {
        var p = Probe();
        var first = Load(p, Good);
        Assert.Empty(first.Errors);
        var written = TreeWriter.ToYaml(first.Tree!);
        Assert.Contains("the whole thing", written);
        Assert.Contains("starts it", written);
        Assert.Contains("layout", written);
        var second = Load(p, written);
        Assert.Empty(second.Errors);
        Assert.Equal(written, TreeWriter.ToYaml(second.Tree!));
        Assert.Equal(first.Tree, second.Tree);
    }

    // ---------------------------------------------------------------- AC8

    [Fact]
    public void S12_AC8_describe_lists_every_block_with_its_parameters()
    {
        var blocks = new TreeBlocks();
        blocks.Condition("is-cold", "True when cold.", (_, _) => true, new ParamSpec("below", ParamType.Number, true, null, "kelvin"));
        blocks.Action("go", "Goes.", (_, _, _) => Task.FromResult(new ActionResult(true)),
            new ParamSpec("where", ParamType.Text, true, null, "target"), new ParamSpec("fast", ParamType.Boolean, false, false, "hurry"));
        var all = blocks.Describe();
        var cold = Assert.Single(all, b => b.Name == "is-cold");
        Assert.True(cold.IsCondition);
        Assert.Equal("True when cold.", cold.Description);
        Assert.Equal(new[] { "below" }, cold.Parameters.Select(x => x.Name));
        var go = Assert.Single(all, b => b.Name == "go");
        Assert.False(go.IsCondition);
        Assert.Equal(new[] { "where", "fast" }, go.Parameters.Select(x => x.Name));
        Assert.Equal(ParamType.Boolean, go.Parameters[1].Type);
        Assert.False(go.Parameters[1].Required);
        Assert.Equal(false, go.Parameters[1].Default);
    }
}
