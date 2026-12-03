/// Rules for `Value_` setters and forms. `single` runs a chain of rules on one value, `all` and `fast`
/// run them on several named fields, and `fieldValidation` joins values validated elsewhere and
/// reports every field that failed.
module FCQRS.Model.Validation

open System
open System.Text.RegularExpressions


[<Literal>]
let private singleKey = "s"

let inline private execRule acc f = f acc

#if FABLE_COMPILER
[<Literal>]
let private regexOpts = RegexOptions.None
#else
[<Literal>]
let private regexOpts = RegexOptions.Compiled ||| RegexOptions.ECMAScript
#endif

module ValidateRegexes =
    open System
    open System.Text.RegularExpressions

    // Basic, ECMAScript-compatible patterns. Previously these were empty (@""),
    // which matches every string, so IsMail/IsUrl validated nothing and could
    // never surface InvalidEmail/InvalidUrl. These are intentionally simple
    // (one '@' with a dotted domain; an http(s) URL) — tune per your domain.
    let mail = Regex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", regexOpts)
    let url = Regex(@"^https?://[^\s]+$", regexOpts)

/// <summary>
/// The value of a rule chain so far: <c>Invalid</c> after a rule failed, so later rules are skipped.
/// </summary>
type ValidateResult<'T> =
    | Valid of 'T
    | Invalid

    member x.IsValid_ =
        match x with
        | Valid _ -> true
        | _ -> false

    member x.IsInvalid_ = x.IsValid_ |> not

/// <summary>
/// One value passing through a rule chain: its field name, the original input, and the result so far.
/// <c>Test</c> or <c>TestOne</c> starts it, each rule takes and returns it, and <c>End</c> ends it.
/// </summary>
type FieldInfo<'T, 'T0, 'E when 'E: not null> =
    { key: string
      original: 'T
      result: ValidateResult<'T0>
      validator: Validator<'E > }

    member x.Replace<'T1>(result: ValidateResult<'T1>) : FieldInfo<'T, 'T1, 'E> =
        { key = x.key
          original = x.original
          result = result
          validator = x.validator }

/// <summary>
/// Runs rules and records their errors by field name. <c>single</c>, <c>all</c>, and <c>fast</c> create
/// one and pass it to the function that tests the values. With <c>all</c> it records every failed
/// field; with <c>fast</c> it records only the first. A failed chain records the error of its first
/// failed rule and skips the rest.
/// </summary>
/// <example>
/// <code lang="fsharp">
/// single (fun t -> t.TestOne text |> t.Trim |> t.NotBlank Blank |> t.MaxLen 100 TooLong |> t.End)
/// </code>
/// </example>
and Validator<'E when 'E: not null>(all) =
    let mutable errors: Map<string, 'E list> = Map.empty
    let mutable hasError = false
    member __.HasError = hasError

    member __.Errors = errors

    member __.PushError name error =
        if not hasError then
            hasError <- true

        // Append, so a key tested more than once keeps every error recorded for it.
        errors <-
            errors
            |> Map.change name (function
                | Some existing -> Some(existing @ [ error ])
                | None -> Some [ error ])

    /// Records under name the errors of a value validated elsewhere, such as by
    /// ValueLens.TryCreate, and returns the value: `input.Email |> ValueLens.TryCreate |> t.Field "email"`.
    /// A failed value returns Unchecked.defaultof<'T>. It never leaves `all` or `fast`, because the
    /// failure makes them return Error, but the code that builds the result must not call it.
    /// Under `fast`, only the first error of the first failed value is recorded. An `Error []` is
    /// recorded as the name with an empty list, so the result is still Error.
    member x.Field (name: string) (result: Result<'T, 'E list>) : 'T =
        match result with
        | Ok value -> value
        | Error fieldErrors ->
            if all then
                for error in fieldErrors do
                    x.PushError name error
            elif not hasError then
                match fieldErrors with
                | first :: _ -> x.PushError name first
                | [] -> ()

            if not hasError then
                hasError <- true
                errors <- Map.add name [] errors

            Unchecked.defaultof<'T>

    member x.Test name (value: 'T) : FieldInfo<'T, 'T, 'E> =
        if not all && hasError then
            { key = name
              original = value
              result = Invalid
              validator = x }
        else
            { key = name
              original = value
              result = Valid value
              validator = x }

    member inline x.TestAsync name (value: 'T) = async { return x.Test name value }

    member inline x.TestOne(value: 'T) = x.Test singleKey value
    member inline x.TestOneOnlySome(value: 'T option) = x.TestOnlySome singleKey value
    member inline x.TestOneOnlySomeAsync(value: 'T option) = x.TestOnlySomeAsync singleKey value
    member inline x.TestOneOnlyOk(value: Result<'T, 'TError>) = x.TestOnlyOk singleKey value
    member inline x.TestOneOnlyOkAsync(value: Result<'T, 'TError>) = x.TestOnlyOkAsync singleKey value

    member __.End<'T, 'T0>(input: FieldInfo<'T, 'T0, 'E>) =
        match input.result with
        | Valid value -> value
        | _ -> Unchecked.defaultof<'T0>

    member x.EndAsync(input: Async<FieldInfo<'T, 'T0, 'E>>) =
        async {
            let! input = input
            return x.End input
        }

    member inline private x.ExecRules rules info map = rules |> List.fold execRule info |> map

    member inline private x.ExecRulesAsync rules info map =
        async {
            let! info = rules |> List.fold execRule info
            return map info
        }

    /// Test rules only if value is Some,
    /// it won't collect error if value is None
    member t.TestOnlySome name (value: 'T option) (rules: (FieldInfo<'T, 'T, 'E> -> FieldInfo<'T, 'T, 'E>) list) =
        match value with
        | Some value -> t.ExecRules rules (t.Test name value) (t.End >> Some)
        | None -> None

    /// Test rules only if value is Ok,
    /// it won't collect error if value is Error
    member t.TestOnlyOk name value (rules: (FieldInfo<'T, 'T, 'E> -> FieldInfo<'T, 'T, 'E>) list) =
        match value with
        | Ok value -> t.ExecRules rules (t.Test name value) (t.End >> Ok)
        | Error err -> Error err

    /// Test rules only if value is Some,
    /// it won't collect error if value is None
    member t.TestOnlySomeAsync
        name
        (value: 'T option)
        (rules: (Async<FieldInfo<'T, 'T, 'E>> -> Async<FieldInfo<'T, 'T, 'E>>) list)
        =
        async {
            match value with
            | Some value -> return! t.ExecRulesAsync rules (t.TestAsync name value) (t.End >> Some)
            | None -> return None
        }

    /// Test rules only if value is Ok,
    /// it won't collect error if value is Error
    member t.TestOnlyOkAsync
        name
        (value: Result<'T, 'TError>)
        (rules: (Async<FieldInfo<'T, 'T, 'E>> -> Async<FieldInfo<'T, 'T, 'E>>) list)
        =
        async {
            match value with
            | Ok value -> return! t.ExecRulesAsync rules (t.TestAsync name value) (t.End >> Ok)
            | Error err -> return Error err
        }

    /// Validate with a custom tester, return ValidateResult DU to modify input value
    member __.IsValidOpt<'T, 'T0, 'T1>
        (tester: 'T0 -> ValidateResult<'T1>)
        (error: 'E)
        (input: FieldInfo<'T, 'T0, 'E>)
        =
        match input.result with
        | Valid value ->
            let result = tester value

            if result.IsInvalid_ then
                input.validator.PushError input.key error

            input.Replace result
        | _ -> input.Replace Invalid

    /// Validate with a custom tester, return bool
    member x.IsValid<'T, 'T0>(tester: 'T0 -> bool) =
        x.IsValidOpt<'T, 'T0, 'T0>(fun v -> if tester v then Valid v else Invalid)

    member __.IsValidOptAsync<'T, 'T0, 'T1>
        (tester: 'T0 -> Async<ValidateResult<'T1>>)
        (error: 'E)
        (input: Async<FieldInfo<'T, 'T0, 'E>>)
        =
        async {
            let! input = input

            match input.result with
            | Valid value ->
                let! result = tester value

                if result.IsInvalid_ then
                    input.validator.PushError input.key error

                return input.Replace result
            | Invalid -> return input.Replace Invalid
        }

    member x.IsValidAsync(tester: 'T0 -> Async<bool>) =
        x.IsValidOptAsync<'T, 'T0, 'T0>(fun v ->
            async {
                let! ret = tester v
                return if ret then Valid v else Invalid
            })

    /// Trims the value. It records no error, and leaves a null string for the next rule to refuse.
    member __.Trim(input: FieldInfo<'T, string, 'E>) =
        match input.result with
        | Valid value when not (isNull (box value)) -> input.Replace(Valid <| value.Trim())
        | Valid _ -> input
        | Invalid -> input

    /// Validate with `String.IsNullOrWhiteSpace`
    member x.NotBlank<'T> err =
        x.IsValid<'T, string> (String.IsNullOrWhiteSpace >> not) err

    /// Test an option value is some and unwrap it
    /// it will collect error
    member x.IsSome error =
        let tester i =
            match i with
            | Some v -> Valid v
            | _ -> Invalid

        x.IsValidOpt<'T, 'T0 option, 'T0> tester error

    /// Defaults of None value, it won't collect error
    member __.DefaultOfNone defaults (input: FieldInfo<'T, 'T0 option, 'E>) =
        match input.result with
        | Valid(Some value) -> input.Replace <| Valid value
        | _ -> input.Replace <| Valid defaults

    /// Test a Result value is Ok and unwrap it
    /// it will collect error
    member x.IsOk<'T, 'T0, 'TError> error =
        let tester i =
            match i with
            | Ok v -> Valid v
            | _ -> Invalid

        x.IsValidOpt<'T, Result<'T0, 'TError>, 'T0> tester error

    /// Defaults of Error value, it won't collect error
    member __.DefaultOfError defaults (input: FieldInfo<'T, Result<'T0, 'TError>, 'E>) =
        match input.result with
        | Valid(Ok value) -> input.Replace <| Valid value
        | _ -> input.Replace <| Valid defaults

    /// Map a function or constructor to the value, aka lift
    /// fn shouldn't throw error, if it would, please using `t.To fn error`
    member x.Map fn =
        x.IsValidOpt<'T, 'T0, 'T1> (fn >> Valid) Unchecked.defaultof<'E>

    /// Converts the value with fn, such as a parse. If fn throws, the field records the given error
    /// and the exception is discarded: `t.To Decimal.Parse NotADecimal`.
    member x.To fn =
        x.IsValidOpt<'T, 'T0, 'T1>(fun t ->
            try
                fn t |> Valid
            with _ ->
                Invalid)

    /// Convert a synchronize validate pipe to asynchronize
    member __.ToAsync(input: FieldInfo<'T, 'T0, 'E>) = async { return input }

    /// Greater then a value, if err is a string, it can contains `{min}` to reuse first param
    member x.Gt (min: 'a) (err: 'E) =
        let err =
            match (err :> obj) with
            | :? string as strErr -> strErr.Replace("{min}", min.ToString()) :> obj :?> 'E
            | _ -> err

        x.IsValid (fun input -> input > min) err

    /// Greater and equal then a value, if err is a string, it can contains `{min}` to reuse first param
    member x.Gte (min: 'a) (err: 'E) =
        let err =
            match (err :> obj) with
            | :? string as strErr -> strErr.Replace("{min}", min.ToString()) :> obj :?> 'E
            | _ -> err

        x.IsValid (fun input -> input >= min) err

    /// Less then a value, if err is a string, it can contains `{max}` to reuse first param
    member x.Lt (max: 'a) (err: 'E) =
        let err =
            match (err :> obj) with
            | :? string as strErr -> strErr.Replace("{max}", max.ToString()) :> obj :?> 'E
            | _ -> err

        x.IsValid (fun input -> input < max) err

    /// Less and equal then a value, if err is a string, it can contains `{max}` to reuse first param
    member x.Lte (max: 'a) (err: 'E) =
        let err =
            match (err :> obj) with
            | :? string as strErr -> strErr.Replace("{max}", max.ToString()) :> obj :?> 'E
            | _ -> err

        x.IsValid (fun input -> input <= max) err

    /// Max length, if err is a string, it can contains `{len}` to reuse first param
    member x.MaxLen len err (input: FieldInfo<'T, 'T0, 'E>) =
        let err =
            match (err :> obj) with
            | :? string as strErr -> strErr.Replace("{len}", len.ToString()) :> obj :?> 'E
            | _ -> err

        x.IsValid (fun input -> not (isNull (box input)) && Seq.length input <= len) err input

    /// Min length, if err is a string, it can contains `{len}` to reuse first param
    member x.MinLen len err (input: FieldInfo<'T, 'T0, 'E>) =
        let err =
            match (err :> obj) with
            | :? string as strErr -> strErr.Replace("{len}", len.ToString()) :> obj :?> 'E
            | _ -> err

        x.IsValid (fun input -> not (isNull (box input)) && Seq.length input >= len) err input

    member x.Enum<'T, 'T0, 'E when 'T0: equality>(enums: 'T0 list) =
        (fun input -> enums |> List.contains input) |> x.IsValid<'T, 'T0>

    // A null string counts as invalid for the string rules below: the input
    // fails the rule instead of throwing ArgumentNullException.
    member x.IsMail (error: 'E) input =
        x.IsValid<'T, string> (fun s -> not (isNull (box s)) && ValidateRegexes.mail.IsMatch s) error input

    member x.IsUrl (error: 'E) input =
        x.IsValid<'T, string> (fun s -> not (isNull (box s)) && ValidateRegexes.url.IsMatch s) error input

    member x.Match (regex: Regex) (error: 'E) input =
        x.IsValid<'T, string> (fun s -> not (isNull (box s)) && regex.IsMatch s) error input

#if FABLE_COMPILER

    member x.IsDigit error input =
        x.IsValid<'T, string> (fun s -> not (isNull (box s)) && String.forall (fun c -> c >= '0' && c <= '9') s) error input

#else

    member x.IsDigit error input =
        x.IsValid<'T, string> (fun s -> not (isNull (box s)) && String.forall (Char.IsDigit) s) error input

#endif


let validateSync all (tester: Validator<'E> -> 'T) =
    let validator = Validator(all)
    let ret = tester validator

    if validator.HasError then
        Error validator.Errors
    else
        Ok ret

let validateAsync all (tester: Validator<'E> -> Async<'T>) =
    async {
        let validator = Validator(all)
        let! ret = tester validator

        if validator.HasError then
            return Error validator.Errors
        else
            return Ok ret
    }

/// Validates every field and returns the tester's result, or each failed field with its errors.
let inline all (tester: Validator<'E> -> 'T) = validateSync true tester

/// Validates until the first field fails and returns the tester's result, or that field's error.
let inline fast (tester: Validator<'E> -> 'T) = validateSync false tester

/// <summary>
/// Like <c>all</c>, for rules that run asynchronously.
/// </summary>
let inline allAsync (tester: Validator<'E> -> Async<'T>) = validateAsync true tester

/// <summary>
/// Like <c>fast</c>, for rules that run asynchronously.
/// </summary>
let inline fastAsync (tester: Validator<'E> -> Async<'T>) = validateAsync false tester

/// Validates one value, as a `Value_` setter does, and returns its result or the errors as a list.
let single (tester: Validator<'E> -> 'T) =
    let t = Validator(true)
    let ret = tester t

    if t.HasError then
        // Test no longer seeds an empty list per field, so a failure always
        // has a non-empty error list. Fall back to all collected errors if
        // the tester used a key other than singleKey.
        match t.Errors.TryFind singleKey with
        | Some errors -> Error errors
        | None -> Error(t.Errors |> Map.toList |> List.collect snd)
    else
        Ok ret

/// <summary>
/// Like <c>single</c>, for rules that run asynchronously.
/// </summary>
let singleAsync (tester: Validator<'E> -> Async<'T>) =
    async {
        let t = Validator(true)
        let! ret = tester t

        if t.HasError then
            match t.Errors.TryFind singleKey with
            | Some errors -> return Error errors
            | None -> return Error(t.Errors |> Map.toList |> List.collect snd)
        else
            return Ok ret
    }

/// Errors of several fields, each name with its errors in the order they were recorded.
type FieldErrors<'E> = Map<string, 'E list>

/// Names the errors of a value validated elsewhere, such as by ValueLens.TryCreate, so that the
/// `fieldValidation` builder can report them beside other fields':
/// `let! email = input.Email |> ValueLens.TryCreate |> field "email"`. An `Error []` stays an
/// Error, with the name and an empty list.
let field (name: string) (result: Result<'T, 'E list>) : Result<'T, FieldErrors<'E>> =
    match result with
    | Ok value -> Ok value
    | Error errors -> Error(Map [ (name, errors) ])

/// Joins the errors of two fields. A name in both keeps the errors of the first, then the second's.
let mergeFieldErrors (first: FieldErrors<'E>) (second: FieldErrors<'E>) : FieldErrors<'E> =
    second
    |> Map.fold
        (fun merged name errors ->
            merged
            |> Map.change name (function
                | Some existing -> Some(existing @ errors)
                | None -> Some errors))
        first

/// Builds the `fieldValidation` computation expression. Values joined with `and!` are all checked and
/// their errors collected; `let!` alone runs the rest only after an Ok, for a rule that needs an
/// earlier value. Nothing in it is null: a failed field has no value to read.
type ValidationBuilder() =
    member _.Return(value: 'T) : Result<'T, FieldErrors<'E>> = Ok value
    member _.ReturnFrom(result: Result<'T, FieldErrors<'E>>) = result

    member _.Bind(result: Result<'T, FieldErrors<'E>>, next: 'T -> Result<'U, FieldErrors<'E>>) =
        Result.bind next result

    member _.BindReturn(result: Result<'T, FieldErrors<'E>>, map: 'T -> 'U) = Result.map map result

    member _.MergeSources(first: Result<'T, FieldErrors<'E>>, second: Result<'U, FieldErrors<'E>>) =
        match first, second with
        | Ok a, Ok b -> Ok(a, b)
        | Error errors, Ok _
        | Ok _, Error errors -> Error errors
        | Error a, Error b -> Error(mergeFieldErrors a b)

/// Validates several fields and reports every one that failed. Its name differs from
/// FsToolkit.ErrorHandling's `validation`, whose errors are one list, so a file can open both:
/// `fieldValidation { let! a = ... and! b = ... return f a b }`. Its result has the same type as `all`'s,
/// so a field can also be a rule chain run with `all`.
let fieldValidation = ValidationBuilder()
