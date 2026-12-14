# ADR-0014: Variables read from the heap share the debugger's variablesReference space

- **Status:** Accepted
- **Date:** 2026-12-14

## Context

The async tools (`list_tasks`, `get_task`, `get_async_graph`, `get_async_callstack`) find every
suspended async method and return the address of its state machine. What that method was doing
when it suspended (its parameters, the locals it keeps across an `await`, and `this`) is stored in
the fields of that state machine. No tool reads them:

- `get_variables` expands a `variablesReference`, and today every reference comes from netcoredbg.
  netcoredbg starts from a stack frame, and a suspended async method has none. It cannot read an
  object from its address either.
- `get_task` returns only the Task's own header.

So a hang in async code ends at "this method waits on that one" without the values that explain
why. The workaround (conditional breakpoints and a rerun) needs a hang that reproduces from a
launch; on an attached process, or on a hang that takes hours to appear, there is none.

ClrMD already holds a consistent view of the heap at every stop
([ADR-0002](0002-two-engines-one-contract.md), [ADR-0008](0008-cross-os-heap-read.md)), on Windows
and Linux, for a launched or an attached process alike. Reading an object's fields from it runs no
code in the target, unlike netcoredbg, which calls every property getter when it lists an object's
children.

## Decision

**One `variablesReference` space, two backers.** A reference the session hands out is backed either
by netcoredbg (as today) or by an object on the heap at the current stop. `get_variables` takes
both and answers in the same shape; the caller does not choose an engine.

1. **Where heap references come from.** Every Task in the results of `list_tasks`, `get_task`,
   `get_async_graph` and `get_async_callstack` carries a `variablesReference`:
   - for an async method's state machine, it expands into what the method's frame would show:
     `this` (from `<>4__this`), the parameters, and the hoisted locals under their source names
     (`<sku>5__2` → `sku`). The compiler's bookkeeping fields (state, builder, awaiters, spilled
     temporaries) are not listed: the async tools already report what they mean;
   - for any other Task, it expands into the Task object's fields.
2. **What a heap-read variable looks like.** The same `{ name, value, type, variablesReference }`
   as a debugger variable, plus `address` for a heap object. Values are formatted from memory:
   numbers, `bool`, `char`, enums as their number, `decimal`, `DateTime`, `TimeSpan`, `Guid`,
   strings quoted (cut at 1024 characters, which the value says), `null`. An object or struct shows
   `{TypeName}` and expands into its fields as stored, inherited ones included, under their
   metadata names (so `<inner>P` and `<Name>k__BackingField` are listed); an array shows `{T[n]}`
   and expands into its elements. Properties are not listed, because listing one means running its
   getter; static fields are not listed either. A value that cannot be read is `<unreadable>`, and
   the type of a null field whose declared type the runtime has not loaded is `?` (ClrMD's stand-in
   for it is named after the element kind, `Object`, which would read as a field declared `object`).
3. **Lifetime.** A heap reference is issued into the current stop's handle map, like a debugger
   one, so it is refused after the target moves on. The read uses the per-stop snapshot that the
   async tools already share, so `list_tasks` + `get_variables` at one stop open the heap once.
4. **Paging.** Heap reads use the same page as debugger reads; `total` is present for them, since
   the number of fields or elements is known ([ADR-0013](0013-bounded-paged-tool-results.md):
   an absent `total` means unknown).
5. **Layering.** Core defines the interface the session uses to read heap children; the ClrMD
   reader in Inspection implements it and is handed to the session manager at startup, as the
   eviction hook is today. Session keeps owning handle issue and dispatch; the tools stay thin.

## Consequences

- A suspended async method's state can be read at the first stop, on an attached process, with no
  rerun and no breakpoint, and without running code in the target.
- The heap path gives object identity (addresses) and shows fields the debugger hides. The
  debugger path is unchanged: it still shows properties, by running their getters.
- Two kinds of value in one tree: a heap-read object shows fields only, a debugger-read one shows
  fields and properties. The guidance has to say which is which, and that only the debugger path
  runs code.
- In an optimised (Release) build the compiler hoists only the locals that live across an `await`,
  so fewer locals exist to show; the state machine is a struct inside the box. Both layouts are
  already handled by the async tools' reader.
- A local declared twice in different scopes of one method has two hoisted fields with one source
  name. Without the current IL offset (a suspended method has no frame) we cannot tell which is in
  scope, so both are listed.
- We depend further on compiler naming conventions (`<>4__this`, `<x>5__N`), which are stable but
  not a specification. A name that does not parse is listed under its metadata name, never dropped.
- Result shapes change additively: `variablesReference` on Tasks and async nodes, `address` on
  heap-read variables, `total` on heap-read pages.

## Alternatives considered

- **A separate tool (`get_object(address)`).** No change to `get_variables`, but two ways to walk
  values, and an agent has to learn which applies where. The point of ADR-0002 is one contract
  whatever engine answers. Rejected.
- **A reference on `get_task` only.** Smaller surface, but one more call on every chain, and the
  agent in the session that motivated this never called `get_task`: it went from `list_tasks` to
  `get_async_callstack`. Rejected.
- **Through netcoredbg.** It needs a frame, and its expression evaluator cannot address an object by
  address. Not possible.
- **Show properties too, by reading backing fields.** Only auto-properties have one, and guessing
  which field backs a property would present a guess as a value. Rejected; the fields are listed
  under their own names.
