# Eggnog architecture

This document describes Eggnog as it is: the model the public library offers, the engine underneath it, how the two
fit together, and how both are tested. It is written for contributors. Users of the package need only the
[README](../README.md) and the XML documentation of the public types.

The reasoning behind most decisions, with the alternatives that were rejected, is in the design record in
[`history/`](history/README.md). The engine's binding conventions are in
[`engine/conventions.md`](engine/conventions.md), and the decisions that still bind new engine code in
[`engine/decisions.md`](engine/decisions.md).

Contents:

1. [Overview](#1-overview)
2. [The library's model](#2-the-librarys-model)
3. [The engine](#3-the-engine)
4. [How the library sits on the engine](#4-how-the-library-sits-on-the-engine)
5. [Testing](#5-testing)
6. [Benchmarks](#6-benchmarks)

---

## 1. Overview

Eggnog is an equality-saturation library: a database of terms and facts, closed under equality (an e-graph), and a
Datalog-style rule engine that runs over it until nothing new can be derived. Its engine is a C# reimplementation of
[egglog](https://github.com/egraphs-good/egglog)'s Rust engine, and its public API is a typed C# API over that
engine. Its main addition, which egglog lacks, is scopes: a tree of contexts that inherit their parent's contents and
store only what they change.

### 1.1 Layers

```
consumer code (C#)
      |
      v
Eggnog (namespace Eggnog, public)
  EGraph, Scope, typed tables (Relation, Function, Constructor), Term and Fact,
  rules and rulesets, queries, schedules, CostModel, Extractor, run reports
Eggnog (namespace Eggnog, internal)
  RuleCompiler -> RuleProgram -> RuleLowering, EngineScope / ContextEngineScope, ScopeGuard,
  ScopeOrigin, ScheduleExecutor, HostBatch, QueryRunner, ExtractionCatalog
      |   same assembly; engine types are internal and named as Relations.X
      v
Eggnog.Relations bridge (internal)
  EGraph, EGraphContext, EGraphRuleBuilder, RunRules / IterationReport, Extractor,
  BaseValues
      v
Eggnog.Relations core (internal)
  Database, SortedWritesTable, DisplacedTable, indexes, Free Join planner and executor,
  Store / Context, layers and hidden rows, layered union-find
```

The library and the engine are one assembly and one NuGet package, `Eggnog`. The engine lives in `src/Eggnog/Relations`
in the namespace `Eggnog.Relations`, and every engine type is `internal`, so the public `Eggnog` types are the only
supported API. A test (`Surface/PublicSurfaceTests`) pins the public surface (`Surface/PublicSurface.txt`) and asserts
that no engine type is public and that no public member's signature mentions one. Library code names engine types
through the child namespace (`Relations.EGraph`, `Relations.FunctionId`) and never writes `using Eggnog.Relations;`,
because several engine and library types share simple names.

### 1.2 Repository layout

| Path | Contents |
|---|---|
| `src/Eggnog` | The library (folders `Graph`, `Tables`, `Terms`, `Rules`, `Scheduling`, `Host`, `Values`, `Extraction`, `Diagnostics`, `Rendering`) and the engine (`Relations/`) |
| `src/Eggnog.Tests` | The library's tests (namespaces `Eggnog.Tests.*`) and, under `Relations/`, the engine's (namespace `Eggnog.Relations.Tests`) |
| `src/Eggnog.Benchmarks` | BenchmarkDotNet benchmarks, run in process; the engine's are under `Relations/` |
| `src/Eggnog.AotCheck` | A small app, never packed, that CI publishes with NativeAOT to check the library stays trimming and AOT compatible |
| `src/dist-nuget`, `src/dist-tests` | Packaging projects driven by `Eggnog.dist.msbuildproj` in CI |
| `ext/egglog` | egglog's sources, as a git submodule: the reference for the port |
| `docs` | This document, the roadmap, the engine's conventions and decisions, and the design history |

---

## 2. The library's model

### 2.1 The graph and its definitions

An `EGraph` is a theory and its database. It holds the column types (`Values`), the tables, the rulesets and their
rules, the queries, and the root of a tree of scopes (`Root`). It holds only managed memory and is not disposable.

Definitions are never sealed. Rules, rulesets and queries may be defined from any thread at any time, and take part
from the next iteration of every run, in the iterations where they may run (sections 2.3 and 2.5). A table definition
may be made from any thread once the root is frozen; before that it throws `InvalidOperationException` if another
thread is using the root at that moment. Definitions are taken under the graph's definition lock and published
copy-on-write to the engine.

`EGraphOptions` sets the root's degree of parallelism (default 1: serial and deterministic; 0 for every processor, as
egglog's `-j 0` when `RAYON_NUM_THREADS` is unset) and whether rule statistics record each rule's query plan.

### 2.2 Column types and values

A column holds either a class or a value.

- **Sorts** are e-class types. A sort is a `readonly record struct` that implements `ISort<TSort>` over a `ClassId` and
  is registered with `EGraph.DefineSort<TSort>(name)`. A `ClassId` carries the scope that returned it (its origin): it
  is usable in that scope and its descendants, and every entry point that takes one checks this and throws
  `ArgumentException` otherwise. Disposing the scope does not change that: its classes stay usable in its live
  descendants and in its calls already in progress, which keep it from being released. Only the library makes
  `ClassId`s; `default(ClassId)` names no class. Two `ClassId`s of one class may differ (`Find` returns the canonical
  one), so classes are compared with `Scope.AreEqual`.
- **Value types** are plain .NET values. Built in: `long`, `int`, `bool`, `double` (egglog's `f64`, with its
  `OrderedFloat` semantics: both zeros are one value, and so are all NaNs, which equal each other and sort above every
  other value; each reads back as the one the graph interned first), `string`, `BigInteger` (egglog's `BigInt`, rendered as egglog renders it, `(from-string "123")`),
  `BigRational` (egglog's `BigRat`, in lowest terms, rendered as egglog renders it,
  `(bigrat (from-string "3") (from-string "4"))`), `ValueTuple` (egglog's `Unit`, one value rendered `()`: the output of a
  function that holds no value, `(function is-even (Math) Unit)`, and of egglog's fallible primitives), and `Set<long>`,
  `Set<int>` and `Set<string>`. Others are registered through
  `ValueStore.Register<T>` (any `IEquatable<T>`, with an optional order and format), `RegisterEnum<TEnum>`,
  `RegisterSet<T>`, `RegisterPair<T1, T2>`, `RegisterVec<T>`, `RegisterMap<TKey, TValue>`, `RegisterMultiSet<T>` and
  `RegisterFn<T1, …, TResult>`.
- **`Pair<T1, T2>`** is egglog's `Pair` container (`ValueStore.RegisterPair<T1, T2>`, named
  `Pair<i64, String>` and so on, with `Primitives.PairOf`, `PairFirst` and `PairSecond`). Its cell is the id of an
  engine container, minted from the graph's id counter as egglog mints its containers' ids; a pair of values is never
  rebuilt, so equal pairs have one cell in every scope, as any value's. It extracts as `(pair a b)` and costs what its
  elements cost.
- **`Vec<T>`** is egglog's `Vec` container, in the same way (`ValueStore.RegisterVec<T>`, named
  `Vec<i64>` and so on, with `Primitives.VecEmpty`, `VecOf`, `VecAppend`, `VecPush`, `VecPop`, `VecLength`,
  `VecContains`, `VecNotContains`, `VecGet`, `VecSet`, `VecRemove` and, for `Vec<long>`, `VecRange`). It extracts as
  `(vec-of a b)` or `(vec-empty)`.
- **Containers of classes**, such as `Set<Node>`, `Vec<Node>`, `Pair<Node, long>`, `Map<Node, long>`,
  `MultiSet<Vec<Node>>` or a function value partially applied to a class, are
  egglog's eq-sort containers. The cell is a container id that the union-find rebuilds as it rebuilds a class's:
  - Two containers become one when their classes merge, as egglog's rebuild makes them. A set keeps one element of
    elements that become one, a map whose keys become one keeps the later key's value in key-cell order, and a
    multiset adds the counts of elements that become one.
  - Containers of one kind that rebuild the same parts are one container for the same cells, whatever column types
    made them, as egglog's of one container type are whatever their sorts: a `Pair<Node, int>` and a `Pair<Node, long>`
    of the same class and number are one, and so are a `Map<Node, bool>` and a `Map<Node, long>` mapping a class to
    `true` and to 1. They become one with others of their layout, and a host batch's check merges them so.
  - Classes order by cell as a set's and a multiset's elements and a map's keys, as egglog's `BTreeSet` and `BTreeMap`
    order them.
  - A function keyed by them sees its rows meet then. A host batch checks those meetings as it checks a sort key's.
  - Such a container is a value to egglog: never unioned, no constructor's output, and a function of one needs a merge
    that decodes no values.
  - A writable root makes one in the graph's environment of its type. A writable child uses one its view holds, its own
    rebuilt copies included, and otherwise makes one in its own container layers, under an id local to it, which its
    ancestors and siblings never see and which goes when it is disposed, as egglog's push interns in its copy (decisions
    row 9; section 3.8, "Interning in a child"). A frozen scope, and a query on one, which runs in a transient child but
    interns nothing, uses those its view holds; one it lacks matches nothing there where the term's value is bound
    already, a query that would bind a variable to one fails, and a write that needs one is refused.
  - Their types register while the root is frozen and its children run, as well as at a writable root, as egglog
    declares a container sort inside a `(push)` (section 3.8, "The container pass").
  - A child merges classes they hold as the root does: a merge in a child, a host write's, a rule's, a write primitive's
    or one the child's rebuild derives, rebuilds the containers it reaches in the child's container layers, as egglog
    rebuilds the copy its push makes (decisions row 9; section 3.8, "The container pass"). A child's host batch checks
    the rows its merges make meet against the containers of its view, those copies included, as the root's batch does.
    Below the root, a host merge is refused before anything is written exactly when the child's rebuild would rewrite a
    row of a function whose merge is not a lattice: when a class such a row names, or holds in a container at any depth,
    loses, or such a container loses its id, merged into one of the view that its rebuild made equal and that has the
    smaller id (section 2.3).
  - egglog's `vec-union` is `Primitives.VecUnion`, a write primitive as egglog's: it unions two vectors' classes
    element by element and returns the first, with no result for two lengths.
    - It runs in a head or a host write, for its effect alone or as a value written, and in a merge such as
      `(vec-union old new)`, which a host batch simulates with its own unions. A rule's body, a query and a read
      refuse it, as egglog's query does.
    - Its unions take effect after the fact or the rule's iteration, as egglog's after the command.
    - It runs in a child as at the root, as egglog's in a push, in the child's rules, host writes and function values'
      applications, its unions the child's (decisions row 9); a merge such as
      `(vec-union old new)` runs only at the root, which alone writes a function whose merge is not a lattice
      (section 2.3).
    - egglog's bare action, `(vec-union a b)` on its own, is `Fact.Exists(Primitives.VecUnion<Node>().Of(a, b))`
      in a head or a host write, run for its effect alone; the union may also be the value of a write.
  - egglog's `multiset-union-values` is `Primitives.MultiSetUnionValues`, a write primitive in the same way: it unions
    a multiset's elements with the first, the element of least cell, and returns it, with no result for an empty
    multiset.
  - egglog has no literal for one, so a rule builds it from terms with its primitives. A host writes or reads one as a
    constant, its classes made canonical first. A constant map whose keys hold classes and are one now is refused:
    which key egglog's rebuild keeps depends on container cells the host's map no longer knows.
  - As a constructor's argument it extracts as its value, the container of its classes, and each class extracts as its
    own term.
- **`Map<TKey, TValue>`** is egglog's `Map` container, in the same way (`ValueStore.RegisterMap`, named
  `Map<i64, String>` and so on, with `Primitives.MapEmpty`, `MapInsert`, `MapGet`, `MapRemove`, `MapLength`,
  `MapContains` and `MapNotContains`). It enumerates in key order, as a `Set` does, so its keys are comparable; its
  container keeps the entries in key-cell order, as egglog's `BTreeMap`, which is the order its term,
  `(map-insert (map-insert (map-empty) k0 v0) k1 v1)`, and its serialized node list them.
- **`MultiSet<T>`** is egglog's `MultiSet` container, in the same way (`ValueStore.RegisterMultiSet`,
  with egglog's first-order `multiset-*` primitives as `Primitives.MultiSet*`). It enumerates in element order, and its
  container keeps the elements in cell order, the order of its term, `(multiset-of a a b)`. `MultiSetPick` and
  `MultiSetPickMax` read that order, as egglog's do: a read over elements no write interned, which egglog's `check` would
  intern in its own order, gives no result where the order decides. Its counts are `long`s, as egglog's are `usize`s.
  Containers compare element by element, so they can be the elements of sets and multisets and the keys of maps.
- **`Set<T>`** is egglog's `Set` container, in the same way (`ValueStore.RegisterSet`, with `Primitives.SetEmpty`,
  `SetOf`, `SetUnion`, `SetIntersect`, `SetDifference`, `SetInsert`, `SetRemove`, `SetContains`, `SetNotContains`,
  `SetLength` and `SetGet`, egglog's `set-*` primitives, and the additions `SetIsSubset` and `SetIsEmpty`). The graph
  registers `Set<long>`, `Set<int>` and `Set<string>` itself. It keeps its elements in element order, and its container
  keeps them in cell order, the order of its term, `(set-of a b)`, and of `SetGet`, which reads that order as egglog's
  `set-get` does: a read over elements no write interned gives no result where the order decides, as `MultiSetPick`'s.
- **Container values** are made on the host with `Set.Of`, `Vec.Of`, `MultiSet.Of` and `Map.Of`, which copy a span,
  or with `From` over a sequence. The first three take one span, not `params` (`Set.Of(["red", "amber"])`), and build
  collection expressions too (`Set<long> s = [1, 2, 3];`): a `params` span would make `Set.Of(array)` the set of one
  array under C# 13 and the set of its elements from C# 14, while one span takes an array as its elements or refuses it
  in every language version. `Map.Of` takes its entries as `params`, which an array of tuples cannot misbind.
- **`UnstableFn<T1, …, TResult>`**, of up to four inputs, is egglog's `UnstableFn` sort (`ValueStore.RegisterFn`, named
  `UnstableFn<(i64, i64), i64>` and so on): a function value, a constructor, a function or a primitive with its leading
  arguments partially applied.
  - `Primitives.UnstableFn<…>(target)` is egglog's `unstable-fn`: a pure primitive of the partial arguments, rendered
    `(unstable-fn "name" args)`; the target is a `FunctionHandle<TResult>`, a `ConstructorHandle<TResult>` or a
    `Primitive`. A host makes a value with `UnstableFn.Of<…>(target, args)` and reads its `Target`, `Name` and
    `Arguments`. egglog has no literal for one, so a rule makes it with `unstable-fn`. A variadic primitive is a target
    at an arity, `VecOf<long>().WithArity(2)`, which egglog infers from the partial arguments and the sort.
  - A write primitive such as `vec-union` runs through a function value where it runs when it is called, a child
    included.
  - The target's parameters must end with the sort's inputs and its result be the sort's output, as egglog's type
    checker requires; a table's result is its handle's type, so a wrong one does not compile. A relation is no target:
    egglog's relation outputs a sort of its own that no function sort names, and no overload takes one.
  - `Primitives.UnstableApp<…>()` is egglog's `unstable-app`. It applies the value to the inputs where the call site's
    context allows the target, as egglog's `FunctionContainer::apply` dispatches (decisions row 12): a constructor
    makes its term where the context writes, a function reads its row where the context reads, and a primitive runs
    where its access is allowed. Anywhere else the application fails, egglog's panic: in a rule, it needs `Naive()`
    to read a function.
  - Its cell is a container id. Its arguments may hold classes whatever the sort's inputs, so a value that holds
    classes is a container of classes, as above, rebuilt when they merge and made at a writable root or in a writable
    child's own container layers, whenever its type was registered, while the root was frozen too. A nested function
    value is rebuilt when it holds classes, where egglog's `rebuild_contents` decides by its sort's inputs. For the same
    reason the type counts as one of classes, so a set, a vector, a pair, a map or a multiset of function values is a
    container of classes, made as above, and rebuilds the values it holds, which egglog's leaves stale when the sort's
    inputs hold no classes, a lasting departure (decisions row 9).
  - It serializes as a node of its target's name, its arguments the children, and extracts as
    `(unstable-fn "name" args)`, costing what its arguments cost.
  - egglog's higher-order container primitives apply one: `Primitives.UnstableVecMap` (`unstable-vec-map`, an element
    with no result dropped), `UnstableMultiSetMap`, `UnstableMultiSetFlatMap` (an element with no result kept),
    `UnstableMultiSetFilter` and `UnstableMultiSetFilterNot` (of a function into `Unit`, the elements it has a result
    for and those it has none for) and `UnstableMultiSetReduce`. Each is pure, and each application runs where the
    call site's context allows the function, as `unstable-app`'s. A multiset's elements go in cell order, egglog's
    representation order, so a reduction folds as egglog's does; in a read, one element no write interned folds last,
    as egglog's `check` interns it after the others, and two or more have no reduction, as with `MultiSetPick`. A
    map's result is a multiset of its own sort, where egglog's copies the input's rebuild flag (decisions row 22).
  - `UnstableMultiSetFillIndex` and `UnstableMultiSetClearIndex` are egglog's `-fill-index` and `-clear-index`, actions
    for their effect (`Fact.Exists`) over a function value's function, keyed by the multiset and an element: the fill
    sets each element's row to its count, in cell order, stopping at the first row there is, a full primitive that
    runs in a naive rule's head or a host write; the clear deletes the rows, a write primitive. A primitive's function
    value has no rows, for which both have no result, as egglog 3.0.0's, where the pin panics; one with partially
    applied arguments is refused.
  - A function into `Unit` applies a function of `Unit` output, which has a result where it has a row, or a primitive
    of `Unit`: `Primitives.Fallible(filter)` is egglog's fallible form of a filter primitive, `<` of `bool-<`,
    `set-contains`, `multiset-contains-swapped`, `!=` and so on, with a result where the filter holds; egglog's other
    fallible primitives are `BooleanPrimitives.Guard` (`guard`) and `Primitives.ValueEq` (`value-eq`).

In the engine every cell is a 32-bit `uint`. Classes are ids; small non-negative integers and booleans are stored
inline; a container (a set, a pair, a vector, a map, a multiset, a function value) is a container id; every other value is interned and stored
as its intern index. Interning pools are
permanent for the life of the graph (egglog's are too): `ValueStore.InternedCount` reports their growth, so a long-lived
host can retire a graph and build a new one. Host reads never intern, and answer as egglog's `check`, which interns: a
value no write interned, a constant or a computation's result, equals only itself and reads back as itself, and as a
key or an output it is in no row, as egglog's newly interned one is in none. A container egglog's `check` interns takes
an id from the graph's counter there and none here, so the ids after it, and the ties extraction and `ordering-min` break
by them, can differ from egglog's. So can the ids after a map constant: it interns one container, its keys in key order,
where its egglog form, a chain of `map-insert`s, also interns the empty map and each map between; written as that chain
(`Primitives.MapInsert`), it interns what egglog's does. A host write interns its literals first, and then its
computations' results, as egglog lowers a command before it evaluates a primitive; and in egglog's order, as its
lowering compiles them (`LiteralOrder`, after `src/core.rs`): a call's literals after those of the calls among its
arguments, and a fact's own literals, its keys' then its value's, after every call in it, so `(F "a" (G "b") "c")`
interns `"b"` first. A container or `BigInt` constant counts as the call egglog writes it as, `(set-of "a" "b")` or
`(from-string "123")`: its parts intern with the calls, and the container or number when the write makes it. A
deletion and a subsumption intern their keys, as egglog's do, whether or not a row is there. A rule or a query interns
its constants when it is defined, in egglog's order of its query and then its head. The query's are those of its atoms
as egglog's lowering leaves them (`ProgramBuilder.Atoms.cs`): a variable equated with a literal takes the literal where
the variable is used, as egglog's `canonicalize` substitutes it, and a fact or a call stated twice counts once, as its
`remove_dup_vars` leaves it. The literals equated with variables that no atom uses intern at the head's start, the last
replacement's first; an equality of two equal literals interns neither. A definition refused interns none: it is checked
first by a lowering that interns nothing, as egglog typechecks a rule before it lowers it. A `birewrite` interns its
left side before its conditions, and its forward rule's constants before its backward rule's, as egglog's desugaring
orders them.

There is one pool per type for the whole graph, and every scope interns into it, a child scope included: the engine's
child databases share their root's base-value registry and container environments by reference, and
`ColumnType<T>.Encode` takes no scope (a container of values is interned without an execution state, from the shared
id counter). So a
value has the same cell in every scope, children and siblings alike, which is what lets joins and not-equal tests
compare raw cells across scopes. What a scope interned stays after the scope is disposed. A container of classes a child
makes is the exception: it lives in the child's own container layers, under a cell local to the child, goes with the
child, and is not counted in `InternedCount` (section 3.8, "Interning in a child"). These operations intern, in any
scope:

| Operation | What it interns |
|---|---|
| A host write (`Make`, `Assume`, `Union`, `Write`) | each new constant that is not stored inline (strings, doubles, `BigInt`s, `BigRat`s, sets, containers, registered values, and `long`s outside `[0, 2^31)`), each fact's in egglog's order, and then each new result of a computation it writes |
| A rule's primitive, in its body or head, during a run | each new result, such as a set that `SetUnion` or `SetIntersect` computes |
| A lattice merge, in a run, a write or a rebuild | each new merged value |
| `DefineRule` (local or global) and `EGraph.DefineQuery` | each new constant, when the rule or query is defined; none when the definition is refused |

Reads, checks and `Until` conditions never intern (`TryEncodeExisting`); a query interns its constants when it is
defined and, when it runs, the new results of the computations in its body, as a rule does. A host that serves requests
from long-lived scopes keeps the pools flat by reusing its literals: a query scope that names only values already
interned interns nothing, and one that names a new string interns the string and whatever the rules compute from it.
`EGraph.Usage` reports the pools' size beside the graph's ids and epochs (section 2.11).

### 2.3 Tables

There are three kinds of table, each typed by up to four key columns, or of any number (`TableHandle` is the untyped
base; `RelationHandle`, `FunctionHandle` and `ConstructorHandle` the bases by kind, and `FunctionHandle<TOut>` and
`ConstructorHandle<TSort>` the bases that carry a function's output type and a constructor's sort, which the calls that
read or write a table's value take, so that the type is inferred and a wrong one does not compile):

| Kind | Defined by | Rows | In the engine |
|---|---|---|---|
| Relation | `DefineRelation<T1, ...>(name)` | a set of key tuples | a function whose output is the unit value; merge: assert equal |
| Function | `DefineFunction<T1, ..., TOut>(name, lattice)` or `(name, merge)` | one output per key (a functional dependency) | a function with a value or class output; merge: the lattice's or the `FunctionMerge`'s, or assert equal without either |
| Constructor | `DefineConstructor<T1, ..., TSort>(name, cost)` | terms: one class per key | a function whose output is a class; default: a fresh id; merge: union the classes |

A table of more than four key columns, as egglog's take, is defined by its key types (`DefineRelationN(name, keys)`,
`DefineFunctionN<TOut>(name, keys, ...)`, `DefineConstructorN<TSort>(name, keys, cost)`), and its `RelationN`,
`FunctionN<TOut>` and `ConstructorN<TSort>` apply to one argument per column, a `params ReadOnlySpan<object>`
(`r.Of(x, 2L, 3L, 4L, "s")`): a term, or a value, which becomes a constant and must be an instance of its column's type.
The count and the types are checked at the call. Otherwise such a table is as a typed one: its output is typed, and its
merges, writes and reads are the same.

A function with a lattice (`ValueLattice<T>`) merges two outputs for one key with the lattice's `Merge`, which must be
associative, commutative and idempotent. Built in: `Max`, `Min` (over `IComparable<T>`), and `Intersect` and `Union`
over `Set<T>`. `ValueLattice<T>.Verify` checks the laws on samples. A function with neither a lattice nor a merge
refuses two different outputs for one key: a host write throws `FactConflictException` without writing the value; a rule
that derives a conflict fails with `RuleEvaluationException`.

A function may output a class, as egglog's `function` of an e-class sort does (`DefineFunction<T1, ..., TSort>`): it
holds the class written for a key without making a term or a union, the rebuild keeps the output canonical, and
extraction leaves it out, as egglog's does. Its merge asserts the classes equal, or is `FunctionMerge.New` or `Old`, or
an expression (`FunctionMerge.Expression`); a lattice or `FunctionMerge.Of` decodes values, and is refused. A host
write's value may then be a constructor term too, made if absent, as egglog's `set` evaluates it, and the class written
again after a union that made it equal holds. Two rows that a union makes meet must hold one class by then: the rebuild
compares them in the pass that makes them meet, under the merges of the passes before it, and its assert-equal merge
panics on two classes that only that pass's congruences would make one, as egglog's does. Its merge then keeps one of
the rows and the rebuild goes on, as egglog's: the row at the key the rebuild keeps canonical, or, when both rows move,
the one the table holds first. The container unions of a pass reach the union-find before its table rebuild, which
fixes an egglog defect (`docs/engine/decisions.md`, the fix of row 23), so a row whose output is a container's class
may move a pass earlier than egglog's: the rows may then meet holding one class where egglog's merge panics, or both
move where egglog's moves one, and the rebuild keeps the other row. A child's rebuild keeps the same row, as egglog's
after a push, whose table holds the ancestors' rows before the child's own and a row it moved at its end: the child
stages the ancestors' rows that move before its own, merges a run's or a flush's rows before its unions, as egglog's
flush leaves them for the rebuild, and re-stamps a row whose container changed in place, which stays at its key, after
the pass's merge, as egglog's refresh. A host batch replays
those passes at the end of the fact whose merge makes the rows meet, a union of the fact, of its primitives or of a
constructor write, and fails that fact after its rebuild, as egglog's command fails there: the merge stands with the
rest of the fact, and `FactConflictException` names the row the rebuild kept, of the function the rebuild's failure
names; a rule's run fails with `RuleEvaluationException`, its unions standing. A failure before the rebuild, of a
rule's write or of a fact where it runs, rebuilds the unions all the same, where egglog leaves them unrebuilt
(section 2.12, item 7). A
batch that merged classes flushes and rebuilds before a later write of such a function, as egglog's next command runs
after the rebuild. A rewrite's right side may not be a function application, which
egglog would look up in the head. Below the root a function with `New`, `Old` or an expression is root-only like any
other, and a union in which a class one of its rows outputs would lose is refused as for its keys.

A function with a merge that is not a lattice (`FunctionMerge<T>`) merges as egglog's `:merge new`, `:merge old` and
`:merge (f old new)` do: `FunctionMerge.New`, `Old` and `Of(name, f)`, where `f` need be neither associative,
commutative nor idempotent, and `Expression((old, new) => term)`, egglog's merge of any expression: primitives,
constants, and applications of functions and constructors, which the merge looks up or makes (`MergeFn::Function`), so
that a merge of classes may make terms, as `(Join old new)` does. A class constant, which must be from the root as a
global rule's must, stands for egglog's global, which egglog lowers to a function of no keys read by the merge: the
merge gives the class as the last rebuild pass left it canonical (`MergeFn.IdConst`, which the root's database keeps and
each rebuild pass refreshes, as the pass rebuilds the global's row), so a merge does not see the unions of its own
flush, such as a rule's run's; and it gives the old value when the old and new agree, at any depth, as that read does,
whatever the function's sort: in a function of another sort, the old value of that sort stands where a class is
expected, as in egglog, so `:merge (vec-push old $g)` of a vector and the same vector pushes the vector itself as an
element, which has no term and does not extract, as in egglog. It keeps the old value where egglog gives the class in
the rebuild's merge of two rows whose containers the same pass makes equal: the pass merges the containers' unions
into the union-find before it rebuilds the tables, where egglog's table rebuild still sees two ids (the engine's fix of
row 23 of the engine map's defect list), so with `:merge (vec-push old $g)`, `(h (A))` at `(vec-of (A))`, `(h (B))`
at `(vec-of (B))` and `(union (A) (B))`, the merged vector's second element is the old vector here and `$g` in egglog.
A union of such an element with another container's id can leave two containers under one id, which a read gives
differently from egglog (section 2.12, item 6). A merge's primitives take their ids as they are, as
egglog's do (decision 22), so within a rule's run they do not see the run's own unions either, and the next rebuild
makes what they made canonical. A batch that merged classes flushes and rebuilds before a write of a function whose
merge holds a class constant, whatever its output, as egglog's next command reads the global after the rebuild.
An expression is checked and lowered when its function is defined, and named by its rendering; a lookup with no row, or
a primitive that throws or has no result, fails the merge as egglog's merge panics, which fails a rule's run or a host
write's flush, and what they wrote stands (section 2.11). A host batch works out an expression of primitives and
constants itself, so its failure fails only the fact; one that calls tables only the engine evaluates, after every write
of the batch, so the batch stages each write as it comes, and flushes what it planned before a later read of the key, a
later write of a table the expression reads, and the write itself after a merge of classes, as egglog's next command
runs after the last one's flush. Each write folds into the value before it, in the order the writes come, so a host
write of the value already there folds again (`(+ old new)` of 2 and 2 is 4), and a union that makes two keys equal
merges the row it keeps, the smaller class's, as the old value with the other as the new, as egglog's rebuild does. A
batch stages its unions after its writes, so after it merges classes it flushes and rebuilds before a write of such a
function whose keys are classes, which then gives egglog's result. A rule's matches reach the merge in the engine's
match order, which is not egglog's (the join-index key order item of [`egglog-3.0.0-todo.md`](egglog-3.0.0-todo.md)), so
a rule that writes one key more than once in an iteration may leave another value than egglog's. A parallel insert (a
flush of many rows with `DegreeOfParallelism` above 1) folds each key's incoming rows before merging them into the
stored row, as egglog's does, so its order is not the serial one, which a batch's own reads assume.

Only the root writes such a function (decision 2 of [`engine/decisions.md`](engine/decisions.md)). Below it the library
refuses, before anything is written: a host write of one; a host merge (a union, a constructor write that gives a term
another class, a write primitive's union, or one the batch's congruence check derives) exactly when the scope's rebuild
would write one of its rows, which the engine refuses: when a class that keys one of its rows or is its value, or that a
container of classes keying or held by one of its rows holds, at any depth, would be the larger, whose rows the rebuild
rewrites; or when such a container would lose its id, which the scope's container pass gives up when it rebuilds another
container of the view, one holding a class or a container the merges displace, to the same content and keeps that one's
smaller id, so that the row is rewritten, or re-stamped for a container it holds that changed. The batch's replay of the
rebuild's passes finds these: it rebuilds, pass by pass, the containers its rows hold and those of the view that hold
what the passes so far displaced and share a layout with a type such rows hold, found through each level's element index
(`ContainerView.AddHolders`, `IContainerColumnType.SharesLayout`), and merges those of one layout that became equal, the
smaller id kept, as the engine does whatever column types made them (section 2.2). Since no container such a row names
or holds changes before a class that loses is held by a container of a kind the row holds, the replay runs below the
root from that merge on, at the end of each fact that changes the batch's congruence check, O(passes × rows of the
check) each time. A merge whose rebuilt containers meet none that such a row names, or meet one that keeps its smaller
id, leaves the row as it is and is not refused. Also refused: a rule local to a child that writes one; and a run in
which a rule that writes one would run below the root, in a child, before any work. One defined on another thread
during a child's run takes no part in it. One case depends on the data, so only the engine refuses it, with its
`InvalidOperationException`: a rule's union below the root that would rewrite one of the function's rows fails the run
(and faults a child).

Each kind of table has its own options, so that each offers only what applies to it. `ConstructorOptions` sets whether
extraction skips its rows (`Unextractable`, egglog's `:unextractable`); a constructor's cost is not an option but a
parameter of `DefineConstructor` (`cost`, by default 1). `RelationOptions` and `ConstructorOptions` set whether the rows
may be subsumed (`Subsumable`, section 2.5); `FunctionOptions` holds no option, since no function can be subsumed.

A theory that needs a contradiction, a fact that says a scope has no model, defines a nullary relation of its own, as an
egglog program would: a rule derives it, `Check` reads it, and `Schedule.Until` wrapped around each step stops a
schedule on it (section 2.6): `Saturate(Until(rules, c))`, egglog's `(saturate (run :until (c)))`, or
`Repeat(n, Until(rules, c))`, egglog's `(run n :until (c))`. `Until(Saturate(rules), c)` checks the fact only once,
before the whole body. It is an ordinary fact, and the scope that holds it stays usable.

A table's name is any non-empty string unique among the user's tables, `@` and a leading `$` included, as in egglog. The
tables the library makes for itself take no name of the user's: a scheduler's worklist is named `$worklist ...`, a name
with a space, which no egglog symbol holds. Since the C# API takes any non-empty name, a user's table may carry the same
name; the two are still two tables, told apart by reference.

### 2.4 Terms and facts

`Term<T>` is an expression of type `T`: a constant (any `T` converts implicitly), a variable (`Var<T>`), a table
application (`f.Of(a, b)` for a function or constructor), a primitive application (`Int64Primitives.Add.Of(x, y)`, or a
user primitive made with `Primitive.Create` or `Primitive.CreatePartial`, of up to four typed parameters or, as egglog's
take, of any number given by their types, its function taking the arguments as a span of objects, valid only during the
call: `PrimitiveN<TResult>`; or, as egglog's primitives over the database, made with `Primitive.CreateRead`,
`CreateWrite` or `CreateFull`, its function also taking the tables to read, write or both, valid only during the call:
`ITableReader`, `ITableWriter`, `ITables`), or a computation over a lambda (`Compute.Of(a, b, (a, b) => ...)`). The
built-in primitives are egglog's, with egglog's names and results, one class per value type: `Int64Primitives` (`i64`),
`DoublePrimitives` (`f64`), `BigIntegerPrimitives` (`BigInt`), `BigRationalPrimitives` (`BigRat`), `BooleanPrimitives`
(`bool`) and `StringPrimitives` (`String`); `Primitives` holds the container primitives, each named with its container's
prefix as egglog's are (`SetUnion` for `set-union`, `VecPush` for `vec-push`), and those over every sort. A comparison
returns a `bool`: as a filter it is egglog's fallible `<` and renders so; as a value it is egglog's `bool-<` for `i64`
and `BigInt`, and an addition for `f64` and `BigRat`, which egglog compares only as filters; any other filter renders as
egglog's `(guard …)`. `or`, string `+` and `set-of` take any number of arguments (`VariadicPrimitive`,
`Primitive.CreateVariadic`, whose `VariadicFunc` takes them as a span valid only during the call). Each call site has
one of egglog's capability contexts (decisions row 12), and a primitive whose access (`Primitive.Access`) it does not
allow is refused there: a semi-naive rule's body neither reads nor writes, its head writes, a naive rule's body reads
and its head does both, a merge writes, a host write does both, a host check and a query read. What is not yet followed
is in decision 22 of [`engine/decisions.md`](engine/decisions.md).
`Fact` is a statement: a relation row (`r.Of(a, b)`), an equality (`t.Is(u)`, which for a function application sets
or matches its output), a disequality (`t.IsNot(u)`), an existence (`Fact.Exists(term)`, egglog's bare call: in a
body or a check, that an application has a row or a primitive's call a result; in a head or a host write, an action
run for its effect alone, a constructor's term made or a primitive called, as egglog runs `(vec-union a b)` or
`(Num 4)`), or a condition (`Fact.True(term)`). The same terms and facts serve rule bodies, rule heads, host writes,
host checks and queries; each use checks that a fact is allowed there.

### 2.5 Rules and rulesets

A ruleset (`DefineRuleset`) is a named group of rules that a schedule runs together. A rule is defined with a builder:

```csharp
rules.DefineRule("a singleton domain makes a path present", r =>
{
    var (p, d) = r.Vars<string, Set<string>>("p", "d");
    r.When(d.Is(dom.Of(p)));          // body: atoms joined over the tables
    r.Where(d, d => d.Count == 1);    // filter, run after the join on every match
    r.Then(present.Of(p));            // head: writes
});
```

- `When` adds body facts, which become atoms of a join. `Where` adds filters (a boolean term or a lambda over bound
  variables). Primitives in the body bind new variables (lets).
- `Then` adds head facts: relation rows, function outputs, constructor terms (made if absent), and equalities
  between classes (unions). `Make` binds a head variable to a term made by get-or-add. `Rewrite(left, right)` is
  shorthand for "where `t = left`, make `t = right`". `Ruleset.DefineBiRewrite` (and `Scope.DefineBiRewrite` for local
  rules) is egglog's `birewrite`: the two rewrites `{name}=>` and `{name}<=`, under the same conditions.
- **Rule callbacks** are egglog's `rust_rule` and `rust_rule_full` (`src/prelude.rs`): `ThenCall(callback)` puts host
  code in the head, which for each match reads the rule's variables (`RuleCallbackContext.Get`) and writes as a head
  does (`Insert`, `Set`, `Make`, `Union`, `Remove`, `Subsume`; `Make(t.Lit, 1L)` and `Set(f, [k], v)` infer the sort and
  the output's type from the handle), staged with the iteration's other writes; it reads no table, as egglog's write
  state reads none, so the rule stays semi-naive. `ThenCallFull` also reads (`FullRuleCallbackContext.TryLookup` of a
  function's value or a constructor's class, `Contains`, `TableSize`) and makes the rule naive, as egglog marks
  `rust_rule_full`'s. Since a callback decides what it writes, its writes are checked when made, not before the run: a
  function whose merge is not a lattice only at the root, a deletion only where the scope may delete, and a subsumption
  only of a subsumable table; a refused write, even one the callback catches, or an exception fails the rule's run, as
  egglog's callback returning `None` panics (section 2.11). Callbacks run on the engine's threads, as primitives do, and
  cannot call into a graph. Under `RunWith` a full callback's rule is queried semi-naively, as egglog builds
  every scheduler's query.
- **Subsumption** is egglog's. `Subsume(term)` and `Subsume(rows)` in a head, and `Rewrite(left, right, subsume: true)`
  (egglog's `rewrite ... :subsume`, which also subsumes the matched left side), mark a row of a relation or
  constructor as subsumed; so do the host's `Scope.Subsume` and `ScopeWriter.Subsume` (section 2.7). The row stays:
  lookups, `Check`, `Get` and `Rows` (whose `TableRow.Subsumed` says so) still find it, and a head that makes the term
  gets its class. But no rule body or query matches it any more (from the next iteration, when a rule subsumed it), and
  extraction skips it. A missing row is inserted subsumed, with its subterms made as usual, and the rule's later head
  items still run. Subsumption is sticky: merges and the unions that rewrite the row keep it, and nothing undoes it.
  What earlier matches derived from the row stays. As in egglog, every relation and constructor is subsumable and no
  function is; `Subsumable = false` on `RelationOptions` or `ConstructorOptions` opts a table out, an addition that
  stores no subsumption cell, so that a table that is never subsumed pays no cell per row and no filter per atom.
- **Deletion** is egglog's `delete`. `Delete(application)` and `Delete(rows)` in a head, and the host's `Scope.Delete`
  (section 2.7), delete the row of a key of a relation, a function or a constructor, if there is one, and nothing else:
  a deleted constructor term's class stays, with its other members and the rows that name it, and making the term again
  mints a new class. The keys are evaluated as head terms, made if absent. Every deletion of an iteration lands before
  its writes, so a row the same iteration writes stays, and a deletion is no change for saturation, as in egglog. A
  relation's fact or a constructor's term in a head writes nothing when the table already holds the row, since egglog
  makes a relation a constructor and looks the row up, so a deletion of it in the same iteration wins and a rule that
  deletes a row and writes it back settles. Every writable scope may delete, as egglog's e-graph may, but below the
  root not from a function whose merge is not a lattice (section 2.3): no deletion can hide a row from a descendant,
  since only a frozen scope has children, and a frozen scope is never written.
- **Heads never read tables**, but in a full rule callback (`ThenCallFull`) or a primitive of full access, a function
  value's application among them, whose rule is naive. A function's output used
  in a head must be matched in the body. This keeps every match a function of the body alone, which is what lets a
  child scope inherit its ancestors' progress (section 3.8).
- `Naive()` makes a rule match in full every time instead of semi-naively.
- A primitive or lambda that throws fails the rule: the run throws `RuleEvaluationException` naming the rule and the
  bindings, and the scope stays usable (section 2.11). A primitive may be partial, as egglog's `-?>` primitives are
  (`Primitive.IsPartial`): it has no result for some arguments. The built-ins are partial where egglog's are (checked
  `i64` arithmetic, division by zero, `log`, `sqrt`, `from-string`); `Primitive.CreatePartial` makes a user's. No result drops the match in a body let, a
  filter and a query; in a head the primitive's function throws, which fails the rule, where egglog panics.

A rule definition is checked and compiled at once (`RuleCompiler`): errors are `RuleDefinitionException`s naming the
rule. The compiler normalizes the builder's draft into a `RuleProgram`, an engine-independent form with registers,
atoms, body steps and head operations, and lowers it (`RuleLowering`) to an engine rule through the bridge's rule
builder. The body's atoms are those that egglog's lowering leaves (section 2.6, on a match's columns), so a fact or a
call stated twice joins once. The primitives among them run after the join in the order of the atoms, as egglog's do
(`egglog-bridge/src/rule.rs:448-470`), so a call never runs for a match that a filter stated before it drops; one that
takes the result of a call stated later waits for it. Every primitive, lambda and lattice becomes an engine external
function. A `CompiledRule` keeps the program and its engine variants: the semi-naive one, and on demand a naive twin
that differential tests use.

### 2.6 Schedules and runs

`Scope.Run(schedule, options, cancellationToken)` runs a schedule in a scope:

| Schedule | Meaning |
|---|---|
| `Run(rulesets)` | one iteration over the union of the rulesets' rules active in the scope; a `Ruleset` converts to it |
| `RunWith(scheduler, ruleset)` | one step of the ruleset under a scheduler: egglog's `step_rules_with_scheduler`, egglog-experimental's `run-with` |
| `Sequence(steps)` | the steps in order, once each |
| `Repeat(n, steps)` | up to `n` passes of the steps, stopping after a pass with no change in which no scheduler held work back (egglog's `can_stop`) |
| `Saturate(steps)` | passes of the steps until one changes nothing and no scheduler held work back |
| `Until(body, facts)` | the body, unless every ground fact already holds (egglog's `:until`) |

One iteration runs every active rule against the same snapshot of the scope, then merges what they staged and rebuilds
(Jacobi-style, as egglog does). A rule is active in a scope when it belongs to a scheduled ruleset and is either
global or local to the scope or one of its ancestors (section 2.8).

A scheduler (`IRuleScheduler`, added with `EGraph.AddScheduler`) is egglog's `Scheduler` (`src/scheduler.rs`). It
chooses which of a rule's matches fire in a step of `RunWith` (`FilterMatches`); the others wait for the next step, and
whether the rule's query runs again is its answer. As egglog does, each rule is split in two over a worklist: a
semi-naive query rule over the rule's body that collects each match's columns, described below, and a naive action
rule over the worklist that runs the head and deletes the row it fired. The two run in two engine iterations, which the
report counts as one. A step changes the scope when a head does; one that changes nothing ends a `Saturate` only when
the scheduler can stop (`CanStop`; `RunReport.CanStop`), as egglog-experimental's `saturate`, the only saturation over
scheduler steps, stops on `can_stop`, and so do the passes of a `Repeat`, as core egglog's `Repeat` stops on `can_stop`.
Upstream never combines the two: egglog-experimental's `repeat` always runs its passes, and core egglog's schedules have
no scheduler steps; a `Repeat` of `RunWith` steps is this library's. `BackOffScheduler` is egglog-experimental's
back-off scheduler (release 1.0.0, for egglog 3.0.0), without the node limit of its later versions. Each scope steps its
own clone of the scheduler, with its own matches left and its own worklists, which are context-private tables
(`FunctionConfig.ContextPrivate`): bookkeeping that descendants never read and that moves no `Version`. A child starts
from what its parent held when the child was made, as egglog's `push` clones the e-graph with its schedulers: the
matches its parent left wait in the child, as do those a failed step of the parent chose but did not apply (section
2.11), and the child's queries continue from its parent's progress (the query rules never seed a watermark from an
ancestor's; the step sets the child's own). This is where egglog's defect 10 goes
([`history/egglog-engine-map.md`](history/egglog-engine-map.md)): egglog's clone and original share part of the buffers.
Its defect 9 goes too: the matches offered hold classes as the scope's canonical members, where egglog's left matches
keep the ids they were found with. As at 5e655cae, the query matches subsumed rows too, and a rule whose match has no
column cannot be scheduled (egglog divides by the length of a match, and panics; 3.0.0 fires the rule). A scheduler runs
on the scope's thread under the engine-call marker, so it cannot call into a graph; one that throws faults the scope.

A match's columns decide how often a scheduled rule fires, since the equal matches among those that a step chooses are
one row of the worklist and fire the head once. They are egglog's: the variables that its lowering leaves the head to
read (`get_free_vars`, `src/core.rs:527-572`), which are not only the variables that the head uses. That lowering, which
the library follows (`ProgramBuilder.Atoms.cs`), makes an atom of each fact and of each call inside it, with a result of
its own; replaces each variable or result that the body equates with another term by that term (`canonicalize`); and of
the atoms that are one call of equal arguments keeps the first and equates the results of the others with its result
(`remove_dup_vars`), again until nothing changes (`src/core.rs:933-1081`). So the equal terms of a body share one column
when the head reads one of them, or when one of them was replaced, whether the head reads it or not; terms that are a
literal have none. `(rule ((R x) (S y)) ((Out x)))` fires once for each `x`, and with `(= z (f y))` in its body once for
each `x` and value of `(f y)`. A class that the caller holds counts as a call without arguments, as the global that
egglog has for it is (`src/ast/remove_globals.rs`), and a container, `BigInt` or `BigRat` constant as the calls that
egglog writes it as, a map as its chain of `map-insert`s; a filter and a disequality are calls whose result is the unit
value. The column of such a call has the same value in every match, so it tells no matches apart, but it counts in
`RuleMatches.TupleLength`, and it is enough for a rule to be scheduled.

Seven things differ from egglog's matches:

- A relation's row has no id here, where a fact is a call in egglog whose result is one. Where egglog has a column for
  the id of a fact stated twice, the library has one for each variable among the fact's arguments, which tell the same
  matches apart. A fact of constants alone has one column, of the unit value. When a union makes two rows of a relation
  one, egglog unites their ids too, and if that changes the id of the row that stays, it finds the row's matches, and
  offers them, again (section 2.12, item 4); the library does not.
- A class that the caller holds is an operand of the library's atoms, where egglog joins with the one row of its global.
  That row is one more atom of egglog's query, which egglog may then decompose, or decompose otherwise (section 3.5).
  So for a rule of more than two atoms, counting its globals', egglog may find, and offer, fewer or more equal matches
  than the library. A step in which every match is chosen fires the rule as often, since equal matches are one row of
  the worklist, unless some of them were left from before a union: egglog's keep the ids they were found with (its
  defect 9), and fire beside the new ones. A plain rule fires once for each match found, so its total may differ; and
  one that has the class only in an equality is matched again in egglog when a union changes the class, since the
  global's row changes, and not here.
- Some of egglog's calls have two forms here, which count as two calls: a constant and the primitive that computes it,
  such as `(set-of 1 2)` as a `Set` and as `Primitives.SetOf` over 1 and 2. A rule whose body states both forms may
  have fewer columns than in egglog, and cannot be scheduled when that leaves it none. The library makes a constant
  whole, so the column of a call inside one, such as the numerator of a `BigRat`, holds the unit value and not the
  call's.
- The head of a subsuming rewrite reads the class that the body bound for a call inside its left side (decision 20 of
  [`engine/decisions.md`](engine/decisions.md)), so that class has a column, beside those of the call's variables. The
  variables have theirs in egglog too, whose head evaluates the left side's arguments again
  (`src/ast/desugar.rs:320-334`).
- A rule callback (`ThenCall`) may read any variable of its rule, so each one that the body binds has a column, where
  egglog's `rust_rule` lists the variables that its callback gets, and only those are read (`src/prelude.rs:464-504`).
  Under a scheduler a callback that needs only some of them may run more often than egglog's.
- `RuleMatch.Get` answers to every variable of the rule that has a value in the match: to all of those that the body
  equates with each other, and to one that it equates with a literal. egglog's `get_value` (`src/scheduler.rs:53-59`)
  panics on a variable that its lowering replaced, though its documentation promises the variable's value: a defect of
  egglog's that is fixed here.
- A column whose value no variable of the rule has is named by a label, `$Mul0` for the class of a call of `Mul` or
  `$rw0` for the class of a rewrite, where egglog has the symbol that its lowering made up. A scheduler sees the
  columns' names only in the message of `Get`, as egglog keeps them private (`src/scheduler.rs:40-52`), and should not
  rely on a label, though `Get` answers to one: labels may repeat, and a rule may have a variable of the same name, for
  which `Get` then answers, or refuses the name if the variable has no value in the match.

`RunOptions` bounds a run: `IterationLimit` (iterations, a `RunWith` step counting as one), `TimeLimit` and `RowLimit`
(rows in the scope's own layers). All three are off by default, so a `Saturate` runs until nothing changes, as egglog's
does. Limits and cancellation are checked before every iteration; an iteration cannot be interrupted, so a run
overshoots by at most one. Reaching a limit is not an error: the run stops soundly with fewer facts, and
`RunReport.StopReason` says why.

`RunReport` gives the iterations, whether the run saturated and whether it changed the scope, search, merge and
rebuild times, and per-rule statistics (matches, search time, iterations with matches, and the plan when
`EGraphOptions.RecordPlans` is set). With `RecordSteps` it keeps one `RunStep` per iteration; an `Observer` receives
each step as it happens and may read the scopes of the run. There are no proofs or per-row
explanations, and no record of which rule wrote a row. Two routes find where a fact came from:

- **The first matching step.** Run with `RecordSteps` and `EGraphOptions.RecordPlans`, find the first step whose
  `Rules` lists a rule that derives the fact, and read the rule (`Rule.ToString()`), the facts it reads
  (`Scope.Rows`) and its plan (`RuleStatistics.Plan`).
- **The observer diff.** An `Observer` snapshots `Scope.Rows` of every table in the step's scope after each step and
  compares the snapshot with the previous one of the same scope. Each row that appeared, and each lattice value that
  changed, is then tied to the step that made it, and the step's `Rules` are its candidate rules. One caveat: the
  candidates are every rule that matched in the step, not only those whose head writes the row's table, so the list can
  be longer than the rules that could have written the row.

Neither route says that leaving a rule out would remove the fact: a fact can come from a chain of rules, or from two
rules at once. To decide that, run again without the rule's ruleset, on a fresh graph, and compare.

### 2.7 Host writes, reads and queries

A scope is written through `Assume(facts)`, `Make(term)` (returns the term's class), `Union(a, b)`, `Subsume(term)` and
`Subsume(rows)`, and `Delete(application)` and `Delete(rows)` (section 2.5), which a `ScopeWriter` does not offer: a
deletion is a call of its own. Each call is one batch; `Write(w => ...)` makes several calls one batch through a
`ScopeWriter`. A batch's facts are egglog's commands, one after the other: a fact that fails keeps what it staged before
it failed, as egglog's failed command does, since its actions run as a rule whose staged writes outlive the panic: the
terms its calls made, and the writes, deletions and unions its primitives made, but not its own write. A write its
primitives made that conflicts keeps the value before it, as egglog's flush does, and the fact fails keeping its own
write and the rest of what it staged; the primitives' writes are planned before the fact's own, as egglog stages them,
so of two writes of one key the primitive's stands. A union of the fact, its primitives' included, that makes two rows
of a function without a merge meet with different outputs stands, as egglog's does: the batch flushes and rebuilds the
fact on its own, after the batch's earlier calls when they merged classes, so that the rebuild keeps the row egglog's
keeps, and the fact then fails keeping all it staged, as egglog's command fails at its rebuild (section 2.3). Its
primitives run once, as egglog's command evaluates them: one over the tables or over classes is planned after the flush
of the earlier calls in the first place, and a pure one over values gives the second plan the result it gave the first.
The same holds in a child. The unions of a fact that fails where it runs, or for a write its primitives made, are
rebuilt with the batch, where egglog's command leaves them unrebuilt (section 2.12, item 7). A refusal egglog's type
checker or the library makes, before anything runs, writes nothing. An `Assume` of several facts then stops, as egglog's
program stops at an error, and the facts before stand; a `Write` callback may catch the failure and go on. A batch is
planned first, reading only: it validates the facts, checks class origins, interns constants, evaluates primitives and
reads function values as egglog's top-level actions do (a read sees the batch's earlier writes, merged by the function's
lattice, as egglog's next command sees the last; the batch stages its unions after its writes, so a call that needs what
a union makes, such as a read of a function whose keys are classes, or in a child a constant container of classes its
view does not hold yet, which its container pass may make by rebuilding its copy of a container the union reaches,
comes after the batch flushes and rebuilds its earlier calls, as egglog's next command comes after the last one's
rebuild), resolves existing terms, mints ids for new ones, keeps only the rows, subsumptions and unions that do not
already hold, checks every conflict of a write of a function without a lattice, finds those a union in the batch
causes through congruence, and below the root refuses every merge that would rewrite a row of a function whose merge
is not a lattice (section 2.3). A fact that throws, for a function read with no value, a primitive with no result
or that throws, or a conflict, fails without faulting the scope. The batch is then staged and flushed: merged, rebuilt,
and visible when the call returns. A batch whose facts all hold already stages nothing, so it moves neither the scope's
`Version` nor any extractor.

Reads never fail for want of a rebuild: `Check(facts)`, `Get(term)`, `TryGet(term, out value)`, `Find(class)`,
`AreEqual(a, b)`, `CountRows(table)` and `Rows(table)`. They see subsumed rows, as egglog's `check` and lookups do, and
compute primitives as `check` does, over values, never interning: a result no write interned is a value all the same,
which `Get` returns and an equality compares as egglog's interned one, and which no row holds. `Version` counts the
effective changes the scope's own calls made to its own contents. `Serialize(options)` is egglog's `EGraph::serialize`:
the scope's view as the graph of the egraph-serialize crate (`SerializedGraph`, and its JSON from `ToJson`), which
egglog's visualizer reads; its departures are decision 23 of [`engine/decisions.md`](engine/decisions.md).

A query (`EGraph.DefineQuery`) is a conjunctive body with variables, defined once and run in any scope with `Any`,
`Count` or `ForEachMatch`, which delivers the distinct bindings in content order. Its atoms skip subsumed rows, as a
rule body's do, since a query is what a host loop matches with in place of a rule. A query is `IDisposable`: dispose a
query made for one request to free its engine rule. A query that fails throws `RuleEvaluationException` without faulting
the scope, since it wrote nothing.

### 2.8 Scopes and local rules

Scopes form a tree under `EGraph.Root`. `CreateChild(options)` makes a child of a frozen scope that starts as a copy of
its parent and costs in proportion to what it touches: it stores only its own writes, and reads everything else from
its ancestors, which are frozen and never change again. A writable scope has no children: `CreateChild` refuses it
with `InvalidOperationException` before it enters it, so it stays as it was.

```
root              frozen: empty, or a shared theory
 +- scope#1       a schema: frozen once its facts and rules are settled
 |   +- scope#3   a query: a writable child per question, disposed after it
 |   +- scope#4   another query, on another thread: children of a frozen scope run concurrently
 +- scope#2       another schema
```

- **Freeze.** `Freeze()` makes a scope read-only for good; its parent is frozen already (the root has none). Freezing
  rebuilds the scope and, below the root, plans the rules its descendants can run on its statistics and builds the
  indexes those plans probe. Reads, queries and extractors of a frozen scope are thread-safe, and each child of a frozen
  scope is independent of its siblings, so a frozen scope is a base that many threads can query and extend at once.
- **Compaction.** A table keeps the rows that later writes replaced until it compacts, which it does when they
  outnumber the rows still current and number more than 16, and always when its scope freezes, so a frozen scope keeps
  none of them for its children to step over. Results never depend on it, but memory and full scans do.
- **Local rules.** `Scope.DefineRule(ruleset, name, define)` defines a rule that is active only in that scope and its
  descendants, for the rulesets a schedule runs. Local rules may be added until the scope is frozen, and are freed when
  it is released. A schema can therefore carry rules compiled from its own declarations.
- **Subsumption in scopes.** A subsumption is a sticky change of the row's subsumption cell, written in the scope that
  makes it, like any other write (decision 1 in [`engine/decisions.md`](engine/decisions.md)). A child's shadows its
  ancestors' row: the child and its descendants stop matching the row, while the ancestors and the siblings still match
  it. A subsumption a scope made before it froze is part of what its children copy.
- **Queries on frozen scopes** run in a transient child created for the call and disposed after it, so the frozen
  scope stays read-only. In a writable scope a query runs as an iteration that writes nothing.
- **Terms that differ by case.** The library does not reason by cases; a host that needs a term that differs by case,
  for a few if-then-else guards, builds it with children: it freezes the scope, opens a child of it per distinct
  condition and assumes the condition, runs the theory there, and extracts the then-branch's best term; it then goes on
  in another child of the frozen scope, where it `Make`s that term inside the theory's if-then-else constructor and
  `Union`s it with the original term.

### 2.9 Extraction

`Scope.Extract(class, costs)` returns the cheapest term of a class as an `ExtractedTerm` (head, arguments, child
terms, cost, and an s-expression `ToString`). `Scope.ExtractVariants(class, count, costs)` returns up to `count`
variants of a class, egglog's `(extract x n)`: one node of the class each, with its arguments' cheapest terms, ordered
by cost, head name and the row's cells as egglog orders them; its departures from egglog are decision 21 of
[`engine/decisions.md`](engine/decisions.md). `CreateExtractor(costs)` returns an `Extractor` that answers several
questions over one state of the scope. A `CostModel` gives each constructor a head cost (its declared cost by
default), optionally a per-row cost function, and value costs (1 by default); a term costs the sum over its nodes.
Unextractable heads and subsumed rows are skipped.

Costs are computed with Knuth's generalization of Dijkstra's algorithm over the classes reachable from the ones asked
about. Ties are broken as egglog's extractor breaks them: a class extracts as the first of its cheapest rows, with
constructors breadth-first from the sort asked about and each table's rows in storage order, whose arguments reached
their costs before the class did in egglog's passes, so the chosen terms are finite, even with zero costs. Costs
are `ulong`s and saturate at `ulong.MaxValue`, as egglog's `u64` costs do at `u64::MAX`; a saturated class with no such
row, where egglog's reconstruction panics, extracts as the first of its rows whose arguments had a cost before it did.
An extractor reads the scope as it was when it was made; using it after a write or run that changed the tables it reads throws, and
so does using it once a constructor defined after it has rows extraction may use.
Extractors over a frozen scope may run concurrently, one per thread.

### 2.10 Threading

- **Thread domains.** Each scope is a thread domain of its own. A domain is used by one thread at a time: every call of
  a writable scope (a batch, a run, a read, a query) holds the domain's guard for its whole length, and a second thread
  gets `InvalidOperationException` at once instead of waiting or interleaving. Only a frozen scope has children, and
  each child has a domain of its own, so siblings under a frozen scope run concurrently.
- **Frozen scopes** are immutable, and their reads, queries and extractors are safe from any number of threads.
- **Parallelism inside one operation** is opt-in. `EGraphOptions.DegreeOfParallelism` sets the root's (default 1:
  serial and deterministic, extraction ties included); with more, the facts are the same but fresh ids, and so
  extraction ties, may differ between runs. 0 means every processor of the machine, as egglog's `-j 0` when
  `RAYON_NUM_THREADS` is unset (that variable is not carried over); a negative degree is refused.
  `ScopeOptions.DegreeOfParallelism` sets one scope's, with the same meanings; children of a frozen scope are serial
  unless it is set. Concurrency across scopes is the caller's: children of a frozen scope run
  on whatever threads the host calls them from.
- **User delegates** (primitives, lambdas, lattices, filters, cost functions) run inside engine calls, possibly on
  several threads at once. They must be pure and must not call into any graph; such a call throws.

### 2.11 Lifetimes and failures

- `Scope.Dispose()` never throws. It makes the scope unusable at once (`ObjectDisposedException` on new calls); its
  calls already in progress complete, and its class values stay usable in its live descendants (section 2.2). Its
  engine state and local rules are released when it has no live children (transient query children included) and no
  call of it is in progress; whichever thread removes the last obstacle releases it. Disposing the root does nothing. So
  a frozen schema can be retired while queries beneath it finish.
- A `RuleEvaluationException` from a run or a write leaves the scope usable, as egglog's failed run or command leaves
  its e-graph (`(fail (run 1))` goes on). There is no rollback. A failure stops the iteration's join, as egglog's panic
  triggers an early stop (`egglog-bridge/src/lib.rs:1459`, `1508`): the batches of matches already formed still run, each
  match keeping what it wrote before a call of its own failed, and the engine merges and rebuilds the iteration before
  it throws (defect 22 of the engine map's list). The iteration counts as run, as egglog sets each rule's
  `last_run_at` before it runs the rules (`egglog-bridge/src/lib.rs:1411-1417`), so a later run does not apply the
  matches of a semi-naive rule that the join had not reached, in the failing rule or another; a naive rule matches in
  full again. A `RunWith` step that fails keeps what egglog 3.0.0's keeps (defect 28): the matches a failed query found
  wait for the next step, and the matches chosen but not applied stay in the worklist, which the next step's action rule
  applies and a child takes from its parent, as egglog's `push` clones them. A failed host write keeps what its calls
  staged before the failure (section 2.7); a flush that fails before a later call of a batch fails that call, and the
  batch goes on.
- A failure with no egglog counterpart faults the scope: a scheduler that throws; below the root, a merge failure that
  a write or run left pending when the epochs ran out in its rebuild, so that the call threw `OverflowException`
  instead, once the scope's next read, write, run or freeze that brings it up to date reports the failure; and an
  exception the engine cannot undo in a child (section 3.8). `Failure` keeps the exception, and every later call except
  `Dispose` throws `InvalidOperationException` with it as the inner exception. A faulted root makes the graph unusable.
- Refusals made before anything changes (`ArgumentException`, a write's `FactConflictException`, a definition error)
  do not fault, nor does the `FactConflictException` of a merge whose rows conflict, which comes after its rebuild.
- A disposed scope gives back its own state, but not what it drew from the graph:

  | State | Left behind after the scope is released |
  |---|---|
  | Its rows, layers, union-find overlay and journal | nothing |
  | Its local rules, their engine rules, variants and call-site external functions | nothing; freed rule and external-function ids are reused |
  | The worklists of its local rules' scheduled forms (section 2.6) | the tables, since an engine table is never freed: each waits for another scheduled rule of the same columns, but one a failed step may have left rows in stays unused |
  | Values it interned: constants, primitive and merge results | all of them, in the graph's pools (section 2.2) |
  | Ids it reserved (one block of 16 for its first term, then blocks doubling up to 4,096) | all of them: ids are never handed out again |
  | Epochs its writes, run iterations and rebuild passes took | all of them: the clock never goes back |

- Ids and epochs are finite: about 2.1 billion ids (`Array.MaxLength`, the largest id a union-find holds) and about 4.3
  billion epochs, shared by every scope of the graph. `EGraph.Usage` returns a `GraphUsage`: `InternedValues`,
  `IdsReserved` against `IdLimit`, `Epochs` against `EpochLimit`, and `FractionUsed`, the larger share. When either
  runs out, every call that needs one throws `OverflowException`: a write that makes a term or merges, a run whose rule
  makes a term or that needs another iteration or pass, `CreateChild`, a freeze that must rebuild, a query read (`Any`,
  `Count` and `ForEachMatch` run the query as a rule, which takes an epoch even on a frozen scope), and any other read
  of a writable scope whose own rebuild ran out before it finished, which the read would finish first (`Check`,
  `TryGet`, `AreEqual`, `CountRows` and the rest). A frozen scope, and a writable one whose rebuilds finished, reads
  facts and terms without an epoch.
- Running out is not a fault, and the scope can be disposed. A write that ran out before its merge is dropped, so the
  scope reads as before. One that ran out in the rebuild after its merge stays written, with the rebuild's finished
  passes committed, so the scope reads it without an epoch unless that rebuild left work undone. Every later call that
  needs an id or an epoch throws the same way, and once the epochs are out the graph creates no more children. A
  long-lived host therefore retires a graph before `FractionUsed` reaches 1: it defines a new graph from the same
  definitions, sends new work to it, and lets the old one go once its last scope is disposed. The library has no helper
  for this; the host owns its definitions.

### 2.12 Differences from egglog

The library offers egglog's core (tables with functional dependencies and merges, union-find with congruence closure,
semi-naive Datalog rules, schedules, primitives, lattices and extraction) and adds scopes. Fidelity with egglog comes
first, so each departure below is to be removed, or confined to the additions, as the roadmap's "Fidelity with egglog"
lists:

1. Queries skip subsumed rows as rule bodies do, where egglog's `check` sees them; the other departures of subsumption
   are listed in decision 20 of [`engine/decisions.md`](engine/decisions.md).
2. Rule heads never read tables, except a full rule callback's (`ThenCallFull`) or a full primitive's, a function
   value's application among them, in its naive rule, and functions have no defaults: a lookup without a row fails.
3. No proofs or explanations.
4. Relations are unit-valued functions rather than constructors over a fresh sort. A relation's row has no id here,
   where each of egglog's takes one from the graph's counter: serialization names and numbers the rows' classes its own
   way (decision 23(a) of [`engine/decisions.md`](engine/decisions.md)), a class made after a row has another number
   than in egglog, and a scheduler's matches have other columns (section 2.6). And when a union moves a row onto
   another, egglog writes the other again if the moved row's id is the smaller (`egglog-bridge/src/lib.rs:1087-1097`,
   `1193-1199`): there a semi-naive rule matches that row again, and fires again, plain or under a scheduler.
5. A rule or a merge expression may not hold a constant container of classes, which egglog's global may be and egglog
   lowers as it lowers a class global (`(let $v (vec-of (A)))` read by a rule or by `:merge $v`); it builds the
   container from terms and class constants with its primitives, such as `Primitives.VecOf`, which gives the same.
6. When a rebuild leaves two different containers under one id, a read of the id gives either of them, where egglog's
   gives the one its rebuild renamed or reinserted last (`core-relations/src/containers/mod.rs:411-462`, `521-571`).
   Only an ill-typed element, the old value of another sort that a merge's class constant keeps, puts a container's
   id in a class column, so only a union of such an element reaches it: with `:merge (vec-push old $g)`, `(h)` set
   twice to `(vec-of (B))` and `(h3)` twice to `(h)`, `(union (vec-get (h) 1) (vec-get (h3) 2))` makes
   `(vec-length (h))` 1 here and 2 in egglog. egglog's choice follows its hash tables' iteration order when two of
   the containers are renamed, and leaves the other container under the id out of its id-to-container map.
7. A rule's run whose write fails, or whose call panics, and a host fact that fails where it runs (a primitive that
   throws or has no result) or for a write its primitives made, rebuild the unions they made, so a later read sees
   them, where egglog's run and command return at the failure before their rebuild (`egglog-bridge/src/lib.rs:597-599`)
   and leave the unions in the union-find unrebuilt: its checks and queries do not see them until a later command
   rebuilds, which then fails if they make two rows of a function without a merge meet with different outputs. With
   `(rule ((tag x) (= y (W x))) ((union x y)))` and `(rule ((tag x)) ((set (h x) 3)))` after `(set (h (Num 4)) 2)
   (tag (Num 4)) (W (Num 4))`, the run fails in both, and `(check (= (Num 4) (W (Num 4))))` passes here, and in egglog
   only after another command's union.
8. There is no `push` and `pop`. A child of a frozen scope starts as egglog's copy of it at a push (section 2.8), and
   disposing the child goes back to the scope, but the frozen scope takes no more writes, where egglog's e-graph takes
   commands again after its `pop`; and what is defined while the child lives, other than its local rules, stays in the
   graph after it is disposed, where egglog's `pop` drops what its `push` defined. A child also refuses writes to a
   function whose merge is not a lattice (decision 2 of [`engine/decisions.md`](engine/decisions.md)), which egglog's
   pushed e-graph accepts.

Kept by choice, and not a departure to remove: there is no `.egg` front end. Programs are written in C#, and egglog's
tests are ported to the C# API, its `push` and `pop` programs among them (section 5.3), their answers checked against
the egglog binary (the roadmap's "Closed").

---

## 3. The engine

The engine reimplements egglog's Rust crates `core-relations` (tables, indexes, the Free Join planner and executor, the
database), `union-find`, `numeric-id` and `concurrency`, the bridge `egglog-bridge` (functions, rules, semi-naive
evaluation, rebuilding) and egglog's extractor, file by file, keeping their algorithms, invariants, fast paths and
complexity. Where egglog has a defect, the port fixes it and the comment cites the Rust file and line; the defects are
listed under "egglog defects: what the port does instead" in
[`history/egglog-engine-map.md`](history/egglog-engine-map.md). On top of that port sit colored contexts, which egglog
does not have.

The engine is written for speed: no allocation per row, match or probe on hot paths; no interfaces, virtual calls or
delegates in per-row loops (struct-constrained generic sinks stand in for Rust's monomorphized closures); pooled
buffers; and bounds checks dropped only after an explicit range check. The rules are in
[`engine/conventions.md`](engine/conventions.md).

### 3.1 Values and ids

A table cell is a `uint` (`Value`). What it means is decided by its column: a class id, a base value (inline or
interned, `BaseValues` with one codec per type, egglog's encodings exactly), a container id, or a timestamp.
`uint.MaxValue` in a row's first cell marks the row deleted. Ids of tables, columns, variables, atoms, rules and so on
are record structs in `Relations/Ids`, held in `DenseIdMap` and `IdVec` collections. Hashing is egglog's FxHash, and
shard selection takes bits below the top seven of the hash.

### 3.2 Tables

`SortedWritesTable` is the table behind every function: egglog's table of the same name.

- **Layout.** Rows are row-major in one append-only buffer. A sharded SwissTable maps each live key to its single live
  row: the key columns form a functional dependency. A deleted or superseded row becomes a tombstone until the table
  compacts (when more than half its rows are tombstones).
- **Writes are staged.** Writers stage rows and removals into mutation buffers, pre-sharded by key hash, possibly from
  many threads. `Merge` applies the removals, then the inserts. A new key is appended; an existing key goes through the
  table's `MergeFunction`, which either returns the new row (appended, the old one tombstoned) or keeps the current row
  (nothing written, so no change is reported and saturation can end).
- **Timestamps.** Each function table is sorted by its timestamp column: stamps are nondecreasing in row order, and a
  run-length index over them turns "rows stamped at or after `W`" into a dense row range in O(log runs). This is what
  makes semi-naive evaluation cheap.
- **Versions.** A table's minor version is its physical row count, so the rows appended since a version are a suffix;
  compaction and clearing start a new generation, which invalidates row ids and every index built on them.
- **Visibility.** Every path that yields rows to a caller skips tombstones (and, in a child context, hidden rows), on
  scans with and without constraints, index builds, refinements, probes and point lookups. egglog misses some of
  these.
- **Parallelism.** Above 20,000 rows, deletes, inserts and compaction run one task per shard. The parallel insert
  stores the merge's output and reports only real changes.

`DisplacedTable` exposes the union-find as a table (section 3.4), and `Table` is the abstract base the catalog and
the planner hold tables by. Scans dispatch on the table kind once per call and then run a non-virtual generic loop.

### 3.3 The database

`Database` owns a catalog of tables with their cached indexes, the merge-dependency strata, the list of tables with
staged writes, the counters (ids, the clock) and the external functions. `MergeAll` merges every notified table, in
dependency-stratum order, and repeats while merges stage more writes (a constructor merge stages unions into the
union-find). Merge functions and external functions report failures through the `ExecutionState`, and the database
keeps the first failure for the caller. Above 10,000 rows in total, database-level operations go parallel.

Indexes (`ColumnIndex`, `TupleIndex`) are built lazily per table and per column set, cached in the catalog, and
refreshed incrementally from the rows appended since their version, or rebuilt in full after a new generation.

### 3.4 Union-find and rebuilding

The union-find is egglog's: `DisplacedUnionFind` keeps the smaller id of two classes as the canonical one, and
`DisplacedTable` exposes one logical row per effective union (`[displaced id, its canonical id, timestamp]`) whose
canonical column is computed on read. To union two ids, stage a row into it; redundant unions are ignored.

After unions, the e-graph is rebuilt to restore congruence: every function table with id columns rewrites the rows
that mention ids displaced since its last rebuild, which may merge rows that become equal, which may stage more
unions, until nothing changes. A table takes the incremental path, probing a rebuild index for the rows that mention
newly displaced ids, when the delta is small against its size, and a full scan otherwise. The bridge alternates this
with refreshing container values until neither changes anything.

### 3.5 Queries: planning and execution

A rule's left-hand side is a conjunctive query over table atoms. The planner (`QueryPlanner`, egglog's
`free_join/plan.rs`) turns it into an immutable plan template in two phases:

1. An optional tree decomposition: min-fill variable elimination produces bags, redundant bags are merged, and the rest
   are chained and evaluated Yannakakis-style, each bag materialized by its message variables.
2. Join planning inside each bag with one of three strategies: Generic Join (`Gj`, one variable per stage,
   intersecting every column that holds it), Free Join by size (`PureSize`), or Free Join over a greedy minimum cover of
   the variables (`MinCover`). The bridge uses `Gj` for rules with more than one atom and `MinCover` for single-atom
   and rebuild rules, as egglog's bridge does.

Planning is deterministic for given statistics. A rule is planned once, on the statistics of the context it first runs
in, or of the frozen context that pre-plans it.

The executor (`JoinRun`, egglog's `free_join/execute.rs`) runs a rule set against one snapshot of the tables. Each
rule's atoms start as trie nodes over their row sets narrowed by the plan's header constraints (timestamp ranges,
constants); each stage either intersects the columns that hold a variable or scans a cover atom and probes the others
through indexes, and the stage order can be adjusted at run time by the sizes it meets. Matches go into batches of the
rule's action program (`Bindings`, `Instr`): lookups, inserts, unions, external calls, assertions. Actions stage
writes; the writes become visible at the merge that ends the run. Serially, the rules run in order on one thread and
the run is deterministic; in parallel, each rule is a task, frames fork into morsels at join positions 0 and 1, and full
action batches run as tasks.

### 3.6 The bridge: functions, rules and iterations

The bridge (`Relations/Bridge`, egglog-bridge) lays an e-graph out on the database: the union-find is table 0, fresh
ids come from counter 0 and timestamps from the clock, counter 1. Each function is a `SortedWritesTable` laid out as
`[keys..., output, timestamp, subsumed?]`, sorted by the timestamp, rebuilding its id-typed columns, with a merge
built from the function's `MergeFn` (assert equal, union ids, a lattice primitive, and so on) and a default for
lookups that miss (fail, a fresh id, a constant).

`EGraphRuleBuilder` records a rule: atoms over functions, left-hand-side primitives, and right-hand-side actions.
**Semi-naive evaluation**: a rule with `n` atoms runs as `n` variants; in variant `i`, atom `i` reads only rows stamped
at or after the rule's watermark `W` (its last successful run), the atoms before it only rows stamped before `W`, and
the atoms after it every row. Each new match is then found exactly once per iteration. A naive rule runs one variant
over every row.

`RunRules` is one iteration: build the rule set, run it, merge, rebuild, and report (`IterationReport`: whether the
rules changed anything, whether the rebuild did and in how many passes, and the timings). Every row written in a run, a
flush or a rebuild pass is stamped with the clock's value when it started, and the clock advances after it. A conflict
in a function without a lattice, a failed lookup, or a failing primitive calls a panic function, which records the
failure and stops the run early; the context then throws `PanicException` after merging what it wrote. A rule's progress
is committed only after a run that recorded no failure.

### 3.7 Extraction

`Relations/Extraction` ports egglog's extractor with costs from Knuth's algorithm instead of a Bellman-Ford fixpoint.
The choices are still egglog's: when each class reaches its cost in egglog's passes follows from the costs, by a second
run of Knuth's algorithm over the rows that cost exactly their class's cost, and a class extracts as the first such row
whose arguments got there before it. The on-demand form, which the library uses, discovers only the classes reachable
from what it is asked about, finding each class's nodes through the cached index on its constructors' output columns,
and extends its graph as later questions reach further; each answer depends only on the rows below the class asked
about, so it is a from-scratch extractor's, rooted at the sort asked about as egglog's `extract` command roots its own.
Over a context, a class's nodes are the rows the context sees, in the order its scan meets them. An `ExtractionWatch`
records the versions of what the extractor read, so a stale extractor throws instead of answering.

### 3.8 Colored contexts

A colored context is a view of a store: its parent's view plus what was asserted in it. The root context is egglog's
database, unchanged; a child context is a copy of its parent that stores only what differs and costs in proportion to
what it touches. Only a frozen context has children, so a child's ancestors never change once it exists.

```
Store
  schema (every table, added at any time), union-find table, id counter, clock
  Root Context ---------- Database (egglog's), DisplacedTable
    Child Context ------- Database of its own layers, UnionFindOverlay + DisplacedJournal,
      |                   HiddenSets over ancestor layers
      Grandchild ...
```

**Ownership.** Each context owns a `Database`. A child's database has its own catalog of layer tables, notification
list, pending queues and size estimate, and shares the store's counters, external functions, strata, containers and
base values by reference. It answers schema questions from the store's schema and planning questions from its view,
so rules are built, planned and run in a child exactly as at the root. Because the registry and the container
environments are shared, a value a child interns has one cell in every context and stays after the child is
disposed, as egglog's push and pop leave interned values behind; a container over base values interned from a child
takes its id from the shared counter, not from the child's blocks, so it is never local to the child. A container of
classes a child interns is the exception: it goes into the child's own container layers ("Interning in a child"
below). A disposed
child frees its own layers, overlay and journal once it has no live children; nothing else.

**Ids and time.** The store has one id counter and one clock. The root mints ids directly; a child mints from blocks
reserved on the shared counter (`IdBlockAllocator`), so ids are unique store-wide and "is this id local to the child"
is an exact, allocation-free test. A child that mints nothing reserves nothing; its first block is 16 ids, and each
later one twice the ids reserved so far, up to 4,096. A context captures the clock at the start of each run, rebuild
pass and write batch, stamps that batch's rows with it, and advances it at the end. Neither counter is reclaimed: a
query scope that makes one term uses 16 ids, and on the predicate test theory a plain query with its snapshot read
takes 12 to 21 epochs, depending on its shape.

Every id mint applies one bound, `UnionFind.MaxId` (`Array.MaxLength - 1`), the largest id a union-find array can
hold: the root's own mints (`Store.CheckId`), a child's blocks, a rule's mint at the root (`Database.IncrementCounter`
bounds the id counter there), and container ids. The clock's bound is `Value.StaleRep`, which is never an epoch
(`Store.CheckEpoch`). Past either, the mint or the clock read throws `OverflowException`, and every path leaves the
context consistent, so running out does not fault a child, unlike other exceptions that escape its runs and
rebuilds:

- host writes mint while they are planned, and a flush that runs out before its merge drops its staged host writes;
- a run reads the clock before its iteration, and a rebuild before each pass; a rebuild that runs out after its first
  pass keeps what the passes that ran did (each pass's merge seals its hidden sets and drops the views it made stale),
  so the context is clean if they left nothing to do, and a later rebuild goes on from the journal mark otherwise;
- a rule search that runs out of ids discards everything it staged, in the layers it created and the ones it found;
- a child's constructor reads the clock before it is published.

`Store.IdsReserved` and `Store.EpochsUsed` report the counters, capped at `Store.IdLimit` and `Store.EpochLimit`; the
library's `EGraph.Usage` is built on them. A read of a writable child whose own rebuild stopped short takes an epoch for
the rest of its passes; a frozen context's reads take none, and a query, which runs as a rule, always takes one.

**The layered union-find.** A child's union-find is a `UnionFindOverlay`, a class table over ids that are canonical in
its parent, with each class's member list, plus a `DisplacedJournal` of the ids that stopped being canonical in it.
`find_child = overlay ∘ find_parent`, one hash probe per level that has merged something.

**Layered tables and hidden rows.** A child creates its layer of a table lazily, on its first write or hide of that
table; the layer is an ordinary single-shard `SortedWritesTable`. What a context sees of a table is a `TableView`: one
layer per depth from the root to the context, each with the set of rows that the context hides in it. A row is visible
when it is live in its layer and not hidden. The first layer from the top that holds a key decides that key's row.
When the child's own unions make a class lose (only losers are marked), the ancestor rows that mention the loser are
hidden and copied, canonicalized, into the child's layer. Hidden sets only grow, are sealed at the end of every merge,
and are never read unsealed.

**Containers in a child.** Every context shares the root's container environments, one per container type. Over them
each child keeps container layers (`ContainerLayers`): per type, created on first use, an own environment and a
grow-only set of the ancestor ids it shadows; an own entry's id is local to the child (from its id blocks) or shadowed
there. Every read of a container by id or by content, in the engine and in the library, goes through the reading
context's `ContainerView`. By id, the nearest level whose layer owns the id answers, and every other level is skipped
untouched after a lock-free test; by content, the content is hashed once and each level with a layer of the type is
probed, nearest first, a hit counting only where no level above it shadows its id; the root answers last. A frozen
context's layers are read without locks, a writable one's and the root's under their shard locks. A scope caches its
view (`Scope.ContainerView`). A pure primitive over classes, in a rule or a merge, a filter and a rule callback read
through the view of the scope that owns the call, and a write primitive, a primitive over the tables and a failed call's
bindings through the view of the execution state's context; the two differ only for a query on a frozen scope, which
runs in a transient child of it that holds no layer, and DEBUG asserts that they read alike. In DEBUG a read of a
container of classes through the root's view also asserts while an engine call of a child whose chain holds a layer
runs. A container's cell that its view does not resolve formats as `#17`, as a class's does. What fills a child's
layers is what it interns ("Interning in a child" below) and its container pass (decisions row 9), over the
displacements of its own unions, whatever made them: a host write's union or constructor write, a rule's, a
write primitive's such as `vec-union`'s, or a merge its rebuild derives. A child's host batch reads the holders the pass
would claim, through the same element indexes and shadow tests (`ContainerView.AddHolders`), to refuse a merge whose
pass would rewrite a row of a function whose merge is not a lattice before anything is written (section 2.3).

**Interning in a child.** A writable child interns a container of classes as egglog interns in the copy its push makes
(`ContainerLayers.GetOrInsert`): it looks the content up through its view, and on a miss its own layer of the type, made
on first use, probes again under the content's shard lock, mints an id from the child's id blocks and inserts it, so the
child's rule tasks that race to intern one content agree on one id and only the winner mints. Rule actions and external
functions reach it through their execution state (`ContainerEnv.GetOrInsert` redirects a child's state there, one field
test at the root), the bridge's `EGraphContext.GetContainerValue` through the child's view, and the library's encodes
through the scope's (`ContainerClasses.Intern`). The id is local to the child, so the layer owns it, no ancestor or
sibling sees the container, and disposing the child drops it with its layers. The child's id blocks are reserved on the
shared counter after it was created, so the local id is larger than every id that existed then, and a container that
existed before the child wins any later merge with it, as in egglog's push. The child's container pass rebuilds what it
interned as it rebuilds what it claimed. A frozen context interns no new container of classes, nor does a query on a
frozen scope, which runs in a transient child but uses only what the frozen scope's view holds; a transient child keeps
no layer, and in DEBUG the query asserts that no cell it returns is an id local to the transient. Interning is immediate
and never rolled back, as in egglog. The bridge registers a container type from a child as from the root; registration
takes the container environments' writer lock, so children of a frozen root, each on its own thread domain, may register
at once.

**The container pass.** Each pass of a child's rebuild starts with its container pass (`ContainerLayers.RebuildPass`),
egglog's `rebuild_containers` over the child's view, before its tables' pass, as egglog's rebuild loop runs containers
first. Its delta is the journal's rows since the container mark (`ContainerLayers.ContainerMark`), which it moves to the
end. For each container type that holds ids:

- Phase A claims what holds one of the delta's own losers, or is one: every container that a level below lists for
  it in its element index and that the child sees. A claim shadows the id and places a copy of every entry under it,
  read from the nearest level that owns the id, in the child's layer, merging with an equal content already there
  (`ContainerLayers.Claim`). Every insert or rename into a layer goes through this ownership rule: an own entry's id is
  shadowed there.
- Phase B rebuilds the layer's own environment: incrementally, over the delta's ids, what its element index lists for
  them and the claims, when egglog's test for an incremental rebuild holds (more than 1000 containers), and in full
  otherwise, serially. It runs egglog's rebuild loops, which are generic over an insert policy
  (`IContainerInsertPolicy`): the root's (`RootInsertPolicy`) is egglog's `insert_owned` and compiles to the loops
  without a policy; the child's (`LayeredInsertPolicy`) merges a rebuilt content with an equal one wherever its view
  holds it, the smaller id winning, claiming the other id when it wins, and renames an entry in place only to an id
  the layer owns. Every id a pass claims is rebuilt in that pass.

The unions the merges stage are merged into the union-find before the tables' pass, so that it rewrites, and hides and
copies, the rows naming the containers merged away; only the union-find merges then. Each pass runs one container pass,
as egglog's rebuild loop does at the root, so a child whose own unions collapse rows before the nested containers they
name are equal refuses them as egglog does. The ids of the containers the pass changed in place are closed upward over
the view, egglog's `expand_dirty_id_closure`: the containers of the child's layers that hold a dirty id are dirty, and,
from an id the pass found, so are the containers below that the child sees and that hold one, which are re-stamped but
not claimed. The child's own rows naming a dirty id are re-stamped; the visible ancestor rows naming one the pass found
are hidden and copied with the pass's epoch (`HideReason.Refreshed`), so the child's semi-naive evaluation sees their
new meaning. The child keeps the contents it rebuilt, and no ancestor sees them, so egglog's pop holds. A child is
clean only once its container pass has consumed its journal. Cost: nothing without a registered type that holds ids,
or without a displacement since the last pass; otherwise O(own losers × depth × types) element-index probes, plus
O(size) per revisited container, or the layer's size for a full rebuild, plus the closure's index fan-out and the rows
re-stamped.

A container type may be registered, or a type of values made to hold ids, while the root is frozen and its children
run on other threads, as egglog declares a container sort inside a `(push)`: that changes a definition, not the
root's state, so it takes no domain. The root's container environments publish a new type copy-on-write, and the flag
of one that comes to hold ids with a volatile write, under a writer lock (`ContainerValues.RegisterType`). A child's
container pass looks the types up on each pass, and its layers make a type's layer on first use whatever its id, so
such a type joins every live child's passes from their next one. It holds no container of classes itself, since a
frozen root interns none: what children interned into it holds values only, and the containers of classes they make
live in their own layers.

**Rebuild.** `Context.Rebuild` is the one rebuild loop at every level: egglog's passes at the root; in a child, per
pass the container pass and the merge of its unions, the hide-and-copy of ancestor rows that name its new losers or a
container its container pass changed in place, the rewrite of its own rows, and the merge, which folds rows that come
to share a key in the order egglog's table after a push holds them (section 2.3). Before the root is shared, at its
freeze, it settles: the rows written since its last rebuild are canonicalized.

**Freeze and thread domains.** `Freeze` requires a frozen parent (or none), and only a frozen context has children:
`CreateChild` refuses one that is not before it enters, rebuilds or settles it, so the context stays as it was. Freezing
rebuilds, compacts, builds rebuild and plan indexes, seals staging, compresses or flattens the union-find, builds every
view, and publishes. Each context is a thread domain of its own (`ThreadAffinityGuard`). A second thread entering a
domain is refused rather than made to wait. Children of frozen contexts run side by side, each on the thread its caller
drives it from (section 3.9). A chain may be any depth, as egglog's stack of pushes may: a `LayeredSubset` keeps a
64-bit mask of its nonempty layers below 64 and finds deeper ones by their per-layer entries, and a frame's dense
refinement of a layer past 255, which its entry's layer byte does not hold, is a node the frame owns. Every walk over
the levels of a chain (a rebuild's hide-and-copy step, a view build, a release) is a loop rather than a recursion, so
depth costs no stack. A child's clean test reads only its own level, since its parent is frozen, and a level's view is
built in O(d) plus the unions of the hidden sets. Building a chain of n levels costs O(n²) in all, the ancestor array
each new child copies, where egglog's push copies the e-graph.

**Compaction.** A table compacts on egglog's trigger (more tombstones than half its physical rows, and more than 16),
and at freeze whenever it has a tombstone. Compaction renumbers rows and starts a new generation, while every live
descendant holds hidden sets over its ancestors' row ids of the current generation, which the invariant checker
verifies. Only a frozen context has descendants, and a frozen table never compacts again, so no compaction renumbers the
rows a live descendant names.

**Queries in a child.** A rule set snapshots the views of the tables it reads when it is built (`ViewSnapshot`), and
the search reads only that snapshot. An atom's rows are a `LayeredSubset` over the layers of its view; each prober has
one piece per layer, drivers enumerate their pieces in turn, and probes of several pieces join their hits across
layers. A root's view has one layer, so a root run takes egglog's paths behind a handful of per-stage tests and
allocates nothing more. Layers that a rule task creates during a search are adopted at the next merge round; an empty
layer changes no view.

**Watermarks.** Semi-naive progress is kept per rule and per context (`RuleProgress`), with the rule's id constants as
they were when it last ran. Every id constant of a rule runs in its canonical form in the context that runs it, and a
watermark applies only while those forms are unchanged. A child's first run of a rule may inherit its watermark from an
ancestor's progress (the minimum of the ancestor's watermark and the creation time of the ancestor's child on the path),
provided the rule's actions read no table whose contents can change; then the child matches only what is new to it. A
rule that subsumes reads the row's subsumption cell, so it never inherits. Inheritance changes the work, not the result,
which the tests check, except after a deletion, in the child or in an ancestor before the child's first run: an
inheriting rule, as egglog's semi-naive rules after `push`, does not derive again what the deletion removed, while a
rule that matches in full there (a naive rule, or one that subsumes and so cannot inherit) may.

**Retraction.** The engine supports deletion in every context that can be written ("Deletion across contexts" in
[`engine/decisions.md`](engine/decisions.md)): such a context has no live descendant, which would not see the deletion,
and a child deletes its own rows and hides visible ancestor rows. A merge that is not a lattice merge may be used only
at the root. The library's deletion (section 2.5) is the engine's. Subsumption is not a retraction: a sticky value
change of the row's subsumption cell, merged like an output (decision 1).

**What the root pays.** A few per-call, per-batch, per-probe and per-refinement branches, freeze-time and child-creation
work (each child, a query's transient child included, also allocates its empty container layers, one small object), one
null test per container read through its view, one small object per extracted term tree, shared by its nodes, and one
cheap path compression per merge that no result can observe. Nothing is added per scanned row, per staged row or per
find, and the root's allocation probes pin this.

### 3.9 Parallelism

Parallelism follows egglog's thresholds (table operations above 20,000 rows, rebuilds above 10,000, database-level
operations above 10,000) with a configurable degree of parallelism in place of rayon's pool (`ParallelHeuristics`),
using `Parallel.For` and the thread pool. A graph's degree of parallelism also fixes its tables' shard counts. Children
of frozen contexts add concurrency across contexts, on their callers' threads, in the engine as in the library. A child
of a frozen context is serial unless its options give it threads (`ContextOptions.Parallelism`), so siblings driven by
`N` threads run on those `N` threads and queue no work of their own on the thread pool; siblings given threads of their
own may together use more than the root's, since nothing bounds parallelism across contexts.

---

## 4. How the library sits on the engine

| Library | Engine |
|---|---|
| `EGraph` | one bridge `Relations.EGraph` on a `Store` |
| `Scope` | one `EGraphContext` (the root included), reached through `ContextEngineScope`, plus a `ScopeGuard` for its thread domain and a `ScopeOrigin` for its class values |
| `ClassId` | a class id cell plus the `ScopeOrigin` of the scope that returned it |
| `Relation<...>` | a bridge function `[keys..., unit]`, default the unit value, merge assert-equal |
| `Function<..., TOut>` | a bridge function `[keys..., TOut]`, no default, merge the lattice (flagged as a lattice merge, so children may write it) or assert-equal |
| `Constructor<..., TSort>` | a bridge function `[keys..., id]`, default a fresh id, merge union |
| A rule | a `CompiledRule` (`RuleProgram`) and its engine variants, each one `EGraphRuleBuilder` rule |
| Primitives, lambdas, lattices, query collectors | engine external functions registered by the library |
| One iteration | `EGraphContext.RunRules(rules)` and its `IterationReport` |
| Host writes | `StageRow` (subsumed or not), `StageUnion`, `FreshId`, then `FlushUpdates`, which canonicalizes and rebuilds |
| Host reads | `TryLookup`, `Find`, `TableSize`, `ForEach` on the context |
| Queries | a naive engine rule whose only action is a collector; in a frozen scope, run in a transient child |
| `Freeze`, `CreateChild`, `Dispose` | the context's, with the plans the library asks the freeze to make |
| Extraction | the on-demand `Extractor` over the context, through the graph's `ExtractionCatalog` |

The path of one `Scope.Run`:

```
Scope.Run(schedule)                     enters the scope's ScopeGuard for the whole run
  ScheduleExecutor                      walks the schedule; checks limits and cancellation
    for each Run(rulesets) node:
      rules active in the scope         global rules of the rulesets + local rules of the scope and its ancestors
      EGraphContext.RunRules            one iteration:
        RuleSetBuilder / QueryPlanner     plan each variant (once per rule), snapshot the views
        Database.RunRuleSet               join and run actions, staging writes
        Database.MergeAll                 merge in stratum order
        Context.Rebuild                   restore congruence (and, in a child, hide and copy)
      RunStep, statistics               recorded in the RunReport
```

A host write takes the same guard, plans its batch in `HostBatch`, stages it on the context and flushes; a read takes
the guard (on a writable scope), makes sure the scope's rebuild is finished, and reads the context's view.

---

## 5. Testing

Everything is in one test project, `src/Eggnog.Tests`, an xunit v3 executable with about 12,700 tests that runs in
10-15 minutes per target framework. The engine's tests are under `Relations/` (namespace `Eggnog.Relations.Tests`),
in folders that mirror the engine's; the library's are in the other folders (namespaces `Eggnog.Tests.*`). Both are run
on net8.0 and net10.0 before a change is merged. CI runs the net10.0 build on Windows x64, Linux x64 and arm64, and
macOS x64 and arm64, and the net8.0 build on Windows x64 and Linux x64. It also builds the benchmarks, and publishes
`src/Eggnog.AotCheck` with NativeAOT: the library declares itself AOT compatible, its trimming and AOT analyzer
warnings are errors, and the publish fails on any warning the AOT compiler reports for the whole library.

```
dotnet build src/Eggnog.Tests
src/Eggnog.Tests/bin/Debug/net10.0/Eggnog.Tests.exe                               all tests
src/Eggnog.Tests/bin/Debug/net10.0/Eggnog.Tests.exe -namespace Eggnog.Relations.Tests  the engine's
src/Eggnog.Tests/bin/Debug/net10.0/Eggnog.Tests.exe -namespace "Eggnog.Tests.*"        the library's
src/Eggnog.Tests/bin/Debug/net10.0/Eggnog.Tests.exe -class <FullName>                  one class
```

The engine's correctness rests on several independent kinds of evidence.

### 5.1 Ported tests and reference models

Each engine module carries the Rust unit tests of the module it ports, rewritten as xunit tests, plus property tests
against a simple reference implementation where the module has nontrivial invariants: union-find against a naive
partition, tables against a dictionary with fold semantics, indexes against a naive group-by, subsets against a sorted
set, the planner against golden stage lists from egglog's experiments, and the database's rebuild against a naive
congruence closure.

### 5.2 Differential tests

Random programs run two or three ways, and every observation must agree, modulo renaming of class ids where ids may
differ; the case rules, which run one way, are held to their models instead. A failing program prints itself (several
harnesses shrink it first), and each family's seed count can be raised with an environment variable (`EGGNOG_SEEDS`,
`EGGNOG_CONTEXT_SEEDS` and others, named in each class's documentation).

| Level | Programs | Compared against |
|---|---|---|
| Database (`Relations/Differential`) | random tables, merges, unions, rebuilds, rule sets, clones, layered semi-naive steps | a reference model of tables, union-find and joins |
| Bridge (`Relations/BridgeDifferential`) | random bridge programs, egglog test programs rewritten by hand, programs that panic | three ways: semi-naive bridge, naive bridge, and a naive reference oracle |
| Contexts (`Relations/Contexts`) | random storage programs over context trees (writes, unions, retractions, rebuilds, freeze, dispose), every child created under a frozen context, so only leaves are written | a reference context that copies its parent's chain as it was at its creation, as egglog's push copies the e-graph, and replays it and then its own assertions into a naive e-graph; a reference union-find context that copies its parent's ids and unions at its creation |
| Containers in contexts (`Relations/Contexts`) | random vectors and sets of classes and of containers, with rows naming them, at a root; batches of row writes and unions in a child of the frozen root, and in a grandchild under the child, frozen in turn | a fresh root replaying the batches, the copy egglog's push makes, exactly: every id's class, every container by id and by content, the containers the view holds (each content once), every row; and a naive partition closed under congruence of the containers and of a constructor |
| Rules in contexts (`Relations/Colors`) | random rule programs over context trees, every child created under a frozen context | an operational reference of rules in contexts, in lockstep; the *context = copy* property (a context's saturated view equals a fresh root that replays the chain's writes); seeded against unseeded watermarks |
| Rule layer (`Differential`) | random rule-layer programs with host writes, runs and queries | three ways: semi-naive, naive twins, and a reference interpreter |
| Scopes (`Differential`) | random scope trees, every child created under a frozen scope, with host writes and runs in the writable scopes, local rules and queries | the same program's literal encoding at one root, with contexts as data |
| Case rules (`Differential`) | random discriminated schemas of the predicate test fixture and queries over them | a model-based oracle: what `PredicateTheory`'s case rules derive holds in every model of the program |

Inheritance and parallelism have their own equivalence tests: watermark inheritance on and off must give equal views
with no more matches, and serial and parallel runs must give the same facts. Concurrent children of a frozen context
(rule runs, storage programs, library queries), each driven from a task or thread of its own as a host drives them,
must each equal a serial replay, and serial children running rules must make every call into user code on their own
task's thread, and siblings with the default heuristics must queue no work item on the thread pool (the thread-pool
growth bound); the default tests use fixed seeds, and an opt-in soak (`EGGNOG_CONCURRENT_SOAK`) draws fresh seeds, child
counts and thread counts.

### 5.3 Conformance programs

- egglog's test and web-demo programs that use `push` and `pop`, translated by hand into bridge programs, must give
  egglog's answers. A translation runs every command at one writable root and records it in a log: a `push` marks the
  log, and a `pop` replays the log up to the mark into a fresh e-graph, the copy egglog's `push` saved, so ids rewind
  and what the push defined is gone, while interned base values stay, as egglog's copies share them. The replay is
  exact because the e-graph runs serially. `bdd.egg`'s push block runs instead in a child of the frozen root, as
  egglog runs it in the e-graph its `push` copied, and its `pop` disposes the child; it is also compared with the same
  commands run at a fresh root. There is no `.egg` reader; the translations are C#.
- egglog's programs and probes that use `push` and `pop`, ported by hand to the library, freeze the scope a push copies
  and run the push's commands in a child of it, as egglog runs them in the e-graph its `push` copied. After the `pop`,
  checks of what the `pop` restores read the frozen scope, and a later `push` is another child of it. From the first
  write or run after the `pop`, the commands, and the checks after them, run at the root of a fresh graph that runs the
  commands before the `push` again: the e-graph egglog's `pop` restores. A port of a push block that nothing follows in
  the port may run the block at a fresh root, without the `push`.

### 5.4 Invariant checkers

`EGraphContext.CheckInvariants` checks a context after every step of the context differentials: overlay keys canonical
in the parent, a child's equalities including its parent's, every hidden row with a reason, no child-local id in an
ancestor, lookups agreeing along every path. Debug builds also assert the engine's internal invariants (`Debug.Assert`).

### 5.5 Allocation probes and counters

The performance rules are tested, not only benchmarked. Allocation probes measure `GC.GetAllocatedBytesForCurrentThread`
around hot operations and fail when a root run, a probe or a child operation allocates more than its budget; they run
on their own, after the parallel tests. The executor's counters (`ExecutorCounters`, compiled in but free unless the
process sets `EGGNOG_COUNTERS`) count the ancestor rows a child's run touches, so tests can assert that a child's cost
does not grow with the root. They also count the execution states cloned, by site, the mutation buffers those states
make and the allocations and growths of their buffer maps; the benchmark app's `--executor-counts` mode prints them
per `BasicMath` run. The test suite turns the counters on for itself; CI also runs it once with `EGGNOG_COUNTERS=0`, as
production runs.

### 5.6 Other suites

- The public surface test fails on any change to the public API that `Surface/PublicSurface.txt` does not record.
- Opt-in soaks and seed replays (about a dozen tests) are skipped unless their environment variable is set.
- `Readme/ReadmeExampleTests` runs the code examples of the READMEs verbatim.
- A theory of predicates over document paths (presence, forms, domains, types, numeric bounds, and the simplification of
  predicates) is a shared test fixture under `Predicates/`, in two encodings. `PredicateTheory` uses scopes as the
  contexts: frozen schema scopes, local rules compiled from a schema's declarations, and case rules over set lattices,
  which drop a value of a discriminator's domain whose branch's claims the scope rules out and derive what the branches
  of every value left declare. `ContextArgumentTheory` is the same theory in one flat graph, with contexts as data
  arguments and inheritance written as rules over them, but for its cases: it opens a context per value of a
  discriminator and runs the whole theory there, so it derives what a case reaches through further rules, which the
  scoped case rules, reading only what the branches declare, do not. Tests of scopes, rendering, concurrency and
  diagnostics run over it, and a model-based oracle checks the scoped case rules (section 5.2). The benchmarks hold a
  copy of `PredicateTheory` and its query corpus, on which they time queries on frozen scopes, and
  `BenchmarkFixtureCopyTests` compares the copy with the fixture: what each defines, as the library renders it,
  derives and answers, and the epochs and ids each run takes. A deliberate change to the fixture leaves the copy as
  it is, so that its timings compare across builds, and changes that test instead (section 6).

---

## 6. Benchmarks

`src/Eggnog.Benchmarks` is a console app that uses BenchmarkDotNet as a library with its in-process toolchain. It
holds ports of egglog's benchmarks for tables and union-find, ports of egglog-bridge's `math` and `ac` example
programs (with an example mode that prints what the Rust prints, for side-by-side comparison), a set of root-engine
benchmarks over scans, indexes, the executor, actions and rebuilds, benchmarks of what a child context costs, and
benchmarks of the library through its public API, among them the latency of queries on frozen scopes over a copy of
the predicate test fixture.
Benchmarks with a result to check check it, against a reference model or against known counts, so a broken engine
fails the run instead of producing a number. See [its README](../src/Eggnog.Benchmarks/README.md).
