# 12 Behaviour-tree runtime

**Purpose.** Run trees that are described in YAML and built from C# blocks. **Project:** Automation, folder `Trees`. **Depends on:** 01 only.

## Public interface
```csharp
public enum NodeStatus { Running, Success, Failure }
public sealed class TreeContext { public TimeProvider Time; public IServiceProvider Services; public IDictionary<string, object?> Blackboard; public Action<TreeTrace> Trace; }
public sealed record TreeTrace(string TreeId, string NodeId, NodeStatus Status, string? Note);
public interface ITreeBlocks   // registry; also describes blocks for a later editor
{
    void Condition(string name, string description, Func<TreeContext, BlockArgs, bool> test, params ParamSpec[] parameters);
    void Action(string name, string description, Func<TreeContext, BlockArgs, CancellationToken, Task<ActionResult>> run, params ParamSpec[] parameters);
    IReadOnlyList<BlockSpec> Describe();
}
public sealed record ParamSpec(string Name, ParamType Type, bool Required, object? Default, string Description);
public enum ParamType { Text, Number, Integer, Boolean, Duration }
public sealed record BlockSpec(string Name, bool IsCondition, string Description, IReadOnlyList<ParamSpec> Parameters);
public sealed record ActionResult(bool Ok, string? Note = null);
public sealed class BlockArgs { public T Get<T>(string name); }
public static class TreeLoader { public static TreeLoadResult Load(string yaml, string source, ITreeBlocks blocks); }
public sealed record TreeLoadResult(TreeDefinition? Tree, IReadOnlyList<string> Errors);      // errors contain line and node id
public sealed class TreeRunner { public TreeRunner(TreeDefinition tree, TreeContext ctx); public NodeStatus Tick(); public Task HaltAsync(); }
```

## File format (`behaviours/*.yaml`)
Every node has the same shape, so an editor can read and write it without knowing the blocks:
```yaml
version: 1
id: example
root:
  id: main
  type: sequence
  children:
    - { id: has-power, type: condition, name: facility_online }
    - id: try-start
      type: timeout
      params: { seconds: 30 }
      children:
        - { id: start, type: action, name: start_job }
layout: {}        # optional, ignored by the runtime, kept for an editor
```
Keys: `id` (unique in the file, `[a-z0-9-]+`), `type`, `name` (conditions and actions), `params`, `children`, `comment`. Unknown keys are errors. Duration values are seconds or text like `2m`.

| Type | Children | Behaviour |
|---|---|---|
| `sequence` | 1+ | Runs children in order, resumes at the running one; first Failure fails |
| `guarded_sequence` | 2+ | As `sequence`, but all earlier **conditions** are tested again each tick; one failing halts the running child and fails |
| `selector` | 1+ | First child that does not fail; resumes at the running one |
| `invert` | 1 | Swaps Success and Failure |
| `retry` | 1 | `times` attempts in total, `delay` seconds between them |
| `repeat_until` | 1 | Repeats a child until it fails or `condition` (a condition name in `params`) is true; then Success. `delay` between rounds |
| `timeout` | 1 | Halts the child and fails after `seconds` |
| `always_after` | 2 | Runs the first; then, whatever its result **and also on halt**, runs the second (clean-up). Result is the first's |
| `condition` | 0 | Calls a condition; never Running |
| `action` | 0 | Starts a task on the first tick; Running until it ends |

## Rules
1. `Tick` is synchronous, never blocks, and is not called concurrently. Finished trees start over on the next tick.
2. An exception in a block is Failure with the message as note; it never leaves `Tick`.
3. `HaltAsync` cancels running actions, waits for them at most 10 s, then runs pending `always_after` clean-ups, each at most 15 s. It can be called at any time and twice.
4. Loading checks: structure, child counts, unique ids, known blocks, required and correctly typed params. All errors are reported, not just the first.
5. `Trace` is called only when a node's status changes.
6. No expressions, variables or scripts in YAML. A block that needs logic is written in C#.

## Acceptance criteria
1. Each node type behaves as in the table (one test per row with stub blocks).
2. An action taking 3 ticks is started once.
3. `guarded_sequence` cancels a running action when its earlier condition becomes false.
4. Halting inside `always_after` runs the clean-up exactly once, also when the first child ignored cancellation for 10 s.
5. `timeout` and `retry` follow a fake clock.
6. A file with three mistakes gives three errors with node ids and lines.
7. Loading a file, writing it back as YAML from `TreeDefinition`, and loading again gives an equal tree, with `layout` and `comment` kept.
8. `Describe()` lists every block with its parameters.

## Out of scope
Visual editor, parallel nodes, sub-tree files, hot reload.
