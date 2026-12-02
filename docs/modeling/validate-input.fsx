(**
---
title: 2. Validate input
category: Domain modeling
categoryindex: 5
index: 2
---
*)
(*** hide ***)
#r "nuget: FCQRS.Model, 6.2.0"
#load "../../samples/modeling/fsharp/Account.fs"
#load "../../samples/modeling/fsharp/Opening.fs"

open FCQRS.Model.Validation
open Account
open Opening

let check label actual expected =
    if actual <> expected then
        failwithf "%s: expected %A, got %A" label expected actual

(**
# Step 2: Validate input

A form that opens an account sends three pieces of text: the holder's name, an email address, and a
first deposit. [Step 1](values-that-are-always-valid.html) made a type for each. This step turns the
form into those types, or reports every field that is wrong.

## Two types for one request

The form is its own type, `UnvalidatedOpening`, whose fields are the strings as they arrived. The
domain works with `ValidatedOpening`, whose fields are the constrained types. Code that receives a
`ValidatedOpening` does not check it again: the type says the checks have run.

<!-- sample: modeling/fsharp Opening.fs types -->
```fsharp
/// What a form or an HTTP request sends: text that nothing has checked.
type UnvalidatedOpening =
    { Holder: string
      Email: string
      Deposit: string }

/// A request to open an account whose every field passed its rules.
type ValidatedOpening =
    { Holder: HolderName
      Email: Email
      Deposit: Amount }
```

The two records share their field names, so F# infers the one declared last. A record expression
for the other one needs a type annotation, as the examples below have.

## Collect every error

`all` creates a `Validator`, passes it to your function, and returns `Ok` with the function's result
when no error was recorded. Otherwise it returns `Error` with a map from each field name to its
errors, and the function's result is dropped.

Each field type already has its rules, so the form only has to record what `ValueLens.TryCreate`
returns. `field` does that with the validator's `PushError`:

<!-- sample: modeling/fsharp Opening.fs field -->
```fsharp
/// Records the errors of one field under its name and returns its value.
/// A failed field returns a placeholder that never leaves `all`, because
/// any recorded error makes `all` return Error.
let field (t: Validator<AccountError>) name (created: Result<'T, _>) =
    match created with
    | Ok value -> value
    | Error errors ->
        for error in errors do
            t.PushError name error

        Unchecked.defaultof<'T>
```

The deposit is text, so it is parsed before it becomes an `Amount`. Text that is not a number gets
its own error instead of an exception:

<!-- sample: modeling/fsharp Opening.fs validate -->
```fsharp
let parseDeposit (text: string) : Result<Amount, AccountError list> =
    let style, culture = NumberStyles.Number, CultureInfo.InvariantCulture

    match Decimal.TryParse(text, style, culture) with
    | true, amount -> ValueLens.TryCreate amount
    | false, _ -> Error [ NotANumber ]

let validate (input: UnvalidatedOpening) =
    all (fun t ->
        { Holder = input.Holder |> ValueLens.TryCreate |> field t "holder"
          Email = input.Email |> ValueLens.TryCreate |> field t "email"
          Deposit = input.Deposit |> parseDeposit |> field t "deposit" }
        : ValidatedOpening)
```

A form with three wrong fields reports all three:
*)

let form: UnvalidatedOpening =
    { Holder = ""
      Email = "alice"
      Deposit = "-5" }

let refused = validate form

(*** hide ***)
check "refused" refused (Error(Map [ "deposit", [ NotPositive ]; "email", [ NotAnEmail ]; "holder", [ Blank ] ]))

(**
```text
Error (map [("deposit", [NotPositive]); ("email", [NotAnEmail]); ("holder", [Blank])])
```

Inside the function given to `all`, a failed field holds `null`. Build the result from the fields and
do nothing else with them there: calling a method on a failed field raises `NullReferenceException`.
Put any rule that compares two fields after `validate` returns `Ok`.

## Rules on raw values

The validator's rules also work on a value without a type of its own. `t.Test` names the field, and
the rules run in order. A phone number made only of digits:
*)

let validatePhone (text: string) =
    all (fun t ->
        t.Test "phone" text
        |> t.NotBlank Blank
        |> t.Map (fun (phone: string) -> phone.Trim())
        |> t.IsDigit NotANumber
        |> t.End)

let phone = validatePhone " 5550100 "
let letters = validatePhone "call me"

(*** hide ***)
check "phone" phone (Ok "5550100")
check "letters" letters (Error(Map [ ("phone", [ NotANumber ]) ]))

(**
`phone` is `Ok "5550100"` and `letters` is `Error (map [("phone", [NotANumber])])`. Other rules are
`MinLen`, `MaxLen`, `Gt`, `Gte`, `Lt`, `Lte`, `IsMail`, `IsUrl`, `Match` for a regular expression,
`Enum` for a list of allowed values, `IsSome` and `IsOk` to unwrap an option or a result, and
`IsValid` for any predicate. `t.To parse error` converts the value with a function and records
`error` if the function raises.

## Stop at the first error

`fast` records the first error and then stops checking: every later `t.Test` returns a failed field
without running its rules. Use it when a later rule is expensive.
*)

let firstOnly =
    fast (fun t ->
        let holder = t.Test "holder" "" |> t.NotBlank Blank |> t.End
        let email = t.Test "email" "alice" |> t.IsMail NotAnEmail |> t.End
        holder, email)

(*** hide ***)
check "firstOnly" firstOnly (Error(Map [ ("holder", [ Blank ]) ]))

(**
`firstOnly` reports only the holder. `field` does not consult the mode, because `ValueLens.TryCreate`
has already run the type's rules before `field` sees the result, so `validate` written with `fast`
still reports every field.

For a rule that needs I/O, `allAsync`, `fastAsync`, and `IsValidAsync` take `Async` rules. The next
step keeps that I/O out of validation instead: [Open an account as one function](open-an-account-as-a-function.html).
*)
