(**
---
title: 1. Values that are always valid
category: Domain modeling
categoryindex: 5
index: 1
---
*)
(*** hide ***)
#r "nuget: FCQRS.Model, 6.2.0"
#load "../../samples/modeling/fsharp/Account.fs"

open FCQRS.Model.Data
open Account

let check label actual expected =
    if actual <> expected then
        failwithf "%s: expected %A, got %A" label expected actual

(**
# Step 1: Values that are always valid

This section models the opening of a bank account with the package FCQRS.Model and nothing else from
FCQRS: no actor system, no database, and no aggregate. FCQRS.Model holds the types FCQRS uses for
identifiers and versions, a validation builder, and lenses. It depends only on FSharp.Core and
compiles under Fable, so the same types can also run in a browser.

```text
dotnet add package FCQRS.Model
```

The four steps follow the design Scott Wlaschin describes in *Domain Modeling Made Functional*:

1. A value that reaches the domain has already passed its rules, so the type itself says it is valid.
2. Input from outside is a separate type that nothing has checked.
3. A business process is a function from that input to an event or a list of errors.
4. A change to stored state goes through the same rules that created it.

The code is in `samples/modeling/fsharp`, a console program that runs every example on these pages.
Run it with `dotnet run --project samples/modeling/fsharp`.

## Name the reasons for refusal

Each rule that can refuse a value has a case in one union, so a caller can match on the reason
instead of parsing a message:

<!-- sample: modeling/fsharp Account.fs errors -->
```fsharp
/// Why a value was refused.
type AccountError =
    | Blank
    | TooLong of limit: int
    | NotAnEmail
    | NotANumber
    | NotPositive
    | EmailTaken
```

## A type with a private case

A holder's name is a string with three rules: surrounding spaces are removed, it is not blank, and it
has at most 100 characters. `HolderName` wraps the string in a single-case union. The case is
`private`, so code outside the module `Account` cannot write `HolderName ""`.

The only way to make one is the type's `Value_` member, a pair of functions. The first reads the
string back. The second takes a string and returns `Ok` with a `HolderName`, or `Error` with a list
of `AccountError`. FCQRS.Model calls such a pair a **validated lens**.

<!-- sample: modeling/fsharp Account.fs holder -->
```fsharp
/// A holder's name: trimmed, not blank, and at most 100 characters.
type HolderName =
    private
    | HolderName of string

    static member Value_ =
        (fun (HolderName name) -> name),
        (fun (name: string) (_: HolderName) ->
            single (fun t ->
                t.TestOne name
                |> t.NotBlank Blank
                |> t.Map (fun (name: string) -> name.Trim())
                |> t.MaxLen 100 (TooLong 100)
                |> t.Map HolderName
                |> t.End))
```

`single` runs the rules on one value. Each rule receives the result of the previous one, and after
the first rule that fails, the rest are skipped, so a refused value has one error. `t.Map` changes
the value for the rules after it: the first removes the spaces once `NotBlank` has refused a null or
blank string, and `t.Map HolderName` wraps the string once every rule has passed. `t.End` returns it.

The setter's second argument is the current value, which a lens for a record field needs. A value
type is made from its inner value alone, so it ignores the argument. It must: creating a value passes
`Unchecked.defaultof<HolderName>`, which is `null`.

An email address and an amount of money follow the same shape:

<!-- sample: modeling/fsharp Account.fs email-amount -->
```fsharp
/// An email address with one '@' and a dotted domain.
type Email =
    private
    | Email of string

    static member Value_ =
        (fun (Email address) -> address),
        (fun (address: string) (_: Email) ->
            single (fun t ->
                t.TestOne address
                |> t.NotBlank Blank
                |> t.Map (fun (address: string) -> address.Trim())
                |> t.IsMail NotAnEmail
                |> t.Map Email
                |> t.End))

/// An amount of money greater than zero.
type Amount =
    private
    | Amount of decimal

    static member Value_ =
        (fun (Amount amount) -> amount),
        (fun (amount: decimal) (_: Amount) ->
            single (fun t ->
                t.TestOne amount
                |> t.Gt 0m NotPositive
                |> t.Map Amount
                |> t.End))
```

## Create and read values

`ValueLens.TryCreate` calls the setter. The annotation names the type to create:
*)

let alice: Result<HolderName, AccountError list> =
    ValueLens.TryCreate " Alice "

let nobody: Result<HolderName, AccountError list> =
    ValueLens.TryCreate "   "

let refund: Result<Amount, AccountError list> = ValueLens.TryCreate -5m

(*** hide ***)
check "nobody" nobody (Error [ Blank ])
check "refund" refund (Error [ NotPositive ])

(**
`alice` is `Ok`, `nobody` is `Error [Blank]`, and `refund` is `Error [NotPositive]`.

`ValueLens.Value` reads the inner value back, and the active pattern `ResultValue` does the same in a
binding or a function parameter. `Result.value` from `FCQRS.Model.Data` unwraps an `Ok` and raises
`InvalidOperationException` for an `Error`, so it belongs in tests and in code that has just checked
the result.
*)

let name = alice |> Result.value
let text: string = ValueLens.Value name

let greet (holder: HolderName) =
    let (ResultValue text) = holder
    $"Welcome, {text}"

(*** hide ***)
check "text" text "Alice"
check "greet" (greet name) "Welcome, Alice"

(**
`text` is `"Alice"`: the rules removed the spaces before the value was made.

The types FCQRS itself uses are built the same way. `ShortString`, `LongString`, and `Version` have
validated lenses whose errors are `ModelError` values: a list for the two strings, a single
`ModelError` for `Version`. `CID`, `AggregateId`, and `MessageId` wrap a `ShortString` with a lens
that returns no `Result`. `ValueLens.CreateAsResult "order-42"` validates the string as a
`ShortString` and wraps it in one of them.

## Where the guarantee ends

The private case stops your own code from making an invalid `HolderName`. Three ways around it
remain:

- A serializer builds the case directly and never calls `Value_`, so a `HolderName` read from JSON
  or from a database has not passed the rules. After reading data you do not trust, run them again
  with `ValueLens.IsValidValue`, which returns `false` for such a value.
- `private` hides the case from code outside the module that declares the type. Code in the same
  module can still use it, so keep the types in a module of their own.
- `Unchecked.defaultof<HolderName>` is `null`, as for any union.
*)

let stillValid = ValueLens.IsValidValue name

(*** hide ***)
check "stillValid" stillValid true

(**
The next step, [Validate input](validate-input.html), turns a whole form into these types and reports
every field that is wrong at once.
*)
