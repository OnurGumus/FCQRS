module ModelTests

// FCQRS.Model on its own: constrained values, the validation builder, and validated optics.

open System
open System.IO
open System.Reflection
open System.Text.RegularExpressions
open Expecto
open FCQRS.Model.Data
open FCQRS.Model.Validation
open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators

type Holder = { Name: ShortString; Tags: Map<string, ShortString> }

let private name_: Lens<Holder, ShortString> = (fun h -> h.Name), (fun n h -> { h with Name = n })
let private tags_: Lens<Holder, Map<string, ShortString>> = (fun h -> h.Tags), (fun t h -> { h with Tags = t })

let private short (s: string) : ShortString = ValueLens.TryCreate s |> Result.value

type Counter = { Label: ShortString; Count: int }

/// A record with its own rule, changed through ValueLens.Map and ValueLens.Bind.
type CheckedCounter =
    private
    | CheckedCounter of Counter

    static member Value_ =
        (fun (CheckedCounter counter) -> counter),
        (fun (counter: Counter) (_: CheckedCounter) ->
            if counter.Count < 0 then Error [ MustBeNonNegative ] else Ok(CheckedCounter counter))

let private counter label count : CheckedCounter =
    ValueLens.TryCreate { Label = short label; Count = count } |> Result.value

let private countOf (ResultValue counter: CheckedCounter) = counter.Count
let private labelOf (ResultValue counter: CheckedCounter) = ValueLens.Value counter.Label

let mapBindTests =
    testList "ValueLens.Map and Bind" [
        test "Map runs the rules on the new inner value" {
            Expect.equal (short "Ann" |> ValueLens.Map(fun s -> s + "!") |> Result.map ValueLens.Value) (Ok "Ann!") "ok"
            Expect.equal (short "Ann" |> ValueLens.Map(fun _ -> " ")) (Error [ EmptyString ]) "refused"
            Expect.equal (counter "a" 1 |> ValueLens.Map(fun c -> { c with Count = -1 })) (Error [ MustBeNonNegative ]) "record rule"
        }

        test "Bind runs the field's rule, then the record's" {
            let relabel text (c: CheckedCounter) =
                c |> ValueLens.Bind(fun data -> ValueLens.TryCreate text |> Result.map (fun l -> { data with Label = l }))

            let decrement by (c: CheckedCounter) =
                c |> ValueLens.Bind(fun data -> Ok { data with Count = data.Count - by })

            Expect.equal (counter "a" 1 |> relabel "b" |> Result.map labelOf) (Ok "b") "field ok"
            Expect.equal (counter "a" 1 |> relabel "") (Error [ EmptyString ]) "field error returned as is"
            Expect.equal (counter "a" 1 |> decrement 1 |> Result.map countOf) (Ok 0) "record ok"
            Expect.equal (counter "a" 1 |> decrement 2) (Error [ MustBeNonNegative ]) "record rule after the field"
        }

        test "Bind does not run the setter when f refuses" {
            let mutable called = false
            let refuse (_: Counter) : Result<Counter, ModelError list> = called <- true; Error [ InvalidGuid ]
            Expect.equal (counter "a" 1 |> ValueLens.Bind refuse) (Error [ InvalidGuid ]) "f's error"
            Expect.isTrue called "f ran"
        }
    ]


/// Runs one rule chain on one value and returns its result, as `single` does.
let private one (rule: Validator<string> -> FieldInfo<'T, 'T, string> -> FieldInfo<'T, 'U, string>) (value: 'T) =
    single (fun t -> t.TestOne value |> rule t |> t.End)

let ruleTests =
    testList "rules" [
        test "NotBlank" {
            Expect.equal (one (fun t -> t.NotBlank "blank") "a") (Ok "a") "text"
            Expect.equal (one (fun t -> t.NotBlank "blank") " ") (Error [ "blank" ]) "spaces"
            Expect.equal (one (fun t -> t.NotBlank "blank") (null: string)) (Error [ "blank" ]) "null"
        }

        test "Trim" {
            Expect.equal (one (fun t -> t.Trim) " a ") (Ok "a") "trimmed"
            Expect.equal (one (fun t f -> f |> t.Trim |> t.NotBlank "blank") (null: string)) (Error [ "blank" ]) "null reaches NotBlank"
        }

        test "MaxLen and MinLen" {
            Expect.equal (one (fun t -> t.MaxLen 3 "long") "abc") (Ok "abc") "at the limit"
            Expect.equal (one (fun t -> t.MaxLen 3 "over {len}") "abcd") (Error [ "over 3" ]) "over, with {len}"
            Expect.equal (one (fun t -> t.MaxLen 3 "long") (null: string)) (Error [ "long" ]) "null"
            Expect.equal (one (fun t -> t.MinLen 2 "short") "ab") (Ok "ab") "at the limit"
            Expect.equal (one (fun t -> t.MinLen 2 "under {len}") "a") (Error [ "under 2" ]) "under, with {len}"
        }

        test "Gt, Gte, Lt, Lte" {
            Expect.equal (one (fun t -> t.Gt 5 "> {min}") 6) (Ok 6) "Gt passes"
            Expect.equal (one (fun t -> t.Gt 5 "> {min}") 5) (Error [ "> 5" ]) "Gt refuses the bound"
            Expect.equal (one (fun t -> t.Gte 5 ">= {min}") 5) (Ok 5) "Gte takes the bound"
            Expect.equal (one (fun t -> t.Gte 5 ">= {min}") 4) (Error [ ">= 5" ]) "Gte refuses below"
            Expect.equal (one (fun t -> t.Lt 5 "< {max}") 5) (Error [ "< 5" ]) "Lt refuses the bound"
            Expect.equal (one (fun t -> t.Lt 5 "< {max}") 4) (Ok 4) "Lt passes"
            Expect.equal (one (fun t -> t.Lte 5 "<= {max}") 5) (Ok 5) "Lte takes the bound"
            Expect.equal (one (fun t -> t.Lte 5 "<= {max}") 6) (Error [ "<= 5" ]) "Lte refuses above"
        }

        test "a non-string error is not rewritten" {
            let result = single (fun (t: Validator<ModelError>) -> t.TestOne 1 |> t.Gt 5 MustBeNonNegative |> t.End)
            Expect.equal result (Error [ MustBeNonNegative ]) "the union case is kept"
        }

        test "Enum" {
            Expect.equal (one (fun t -> t.Enum [ "a"; "b" ] "unknown") "a") (Ok "a") "listed"
            Expect.equal (one (fun t -> t.Enum [ "a"; "b" ] "unknown") "c") (Error [ "unknown" ]) "not listed"
        }

        test "IsMail, IsUrl, Match, IsDigit" {
            Expect.equal (one (fun t -> t.IsMail "mail") "a@b.com") (Ok "a@b.com") "mail"
            Expect.equal (one (fun t -> t.IsMail "mail") "a@b") (Error [ "mail" ]) "no dotted domain"
            Expect.equal (one (fun t -> t.IsMail "mail") (null: string)) (Error [ "mail" ]) "null mail"
            Expect.equal (one (fun t -> t.IsUrl "url") "https://example.com/x") (Ok "https://example.com/x") "url"
            Expect.equal (one (fun t -> t.IsUrl "url") "ftp://example.com") (Error [ "url" ]) "other scheme"
            Expect.equal (one (fun t -> t.Match (Regex "^[A-Z]{2}$") "code") "NO") (Ok "NO") "match"
            Expect.equal (one (fun t -> t.Match (Regex "^[A-Z]{2}$") "code") "Nor") (Error [ "code" ]) "no match"
            Expect.equal (one (fun t -> t.IsDigit "digits") "0123") (Ok "0123") "digits"
            Expect.equal (one (fun t -> t.IsDigit "digits") "12a") (Error [ "digits" ]) "a letter"
            Expect.equal (one (fun t -> t.IsDigit "digits") "") (Ok "") "empty passes; pair it with NotBlank"
        }

        test "IsSome, DefaultOfNone, IsOk, DefaultOfError" {
            let some = single (fun (t: Validator<string>) -> t.TestOne(Some 3) |> t.IsSome "missing" |> t.End)
            let none = single (fun (t: Validator<string>) -> t.TestOne(None: int option) |> t.IsSome "missing" |> t.End)
            let fallback = single (fun (t: Validator<string>) -> t.TestOne(None: int option) |> t.DefaultOfNone 7 |> t.End)
            let ok = single (fun (t: Validator<string>) -> t.TestOne(Ok 3: Result<int, string>) |> t.IsOk "failed" |> t.End)
            let error = single (fun (t: Validator<string>) -> t.TestOne(Error "x": Result<int, string>) |> t.IsOk "failed" |> t.End)
            let errorFallback =
                single (fun (t: Validator<string>) -> t.TestOne(Error "x": Result<int, string>) |> t.DefaultOfError 7 |> t.End)

            Expect.equal some (Ok 3) "IsSome unwraps"
            Expect.equal none (Error [ "missing" ]) "IsSome refuses None"
            Expect.equal fallback (Ok 7) "DefaultOfNone records nothing"
            Expect.equal ok (Ok 3) "IsOk unwraps"
            Expect.equal error (Error [ "failed" ]) "IsOk refuses Error"
            Expect.equal errorFallback (Ok 7) "DefaultOfError records nothing"
        }

        test "Map, IsValid, IsValidOpt" {
            Expect.equal (one (fun t -> t.Map String.length) "abc") (Ok 3) "Map"
            Expect.equal (one (fun t -> t.IsValid (fun n -> n % 2 = 0) "odd") 3) (Error [ "odd" ]) "IsValid"

            let half n = if n % 2 = 0 then Valid(n / 2) else Invalid
            Expect.equal (one (fun t -> t.IsValidOpt half "odd") 8) (Ok 4) "IsValidOpt converts"
            Expect.equal (one (fun t -> t.IsValidOpt half "odd") 7) (Error [ "odd" ]) "IsValidOpt refuses"
        }

        test "rules after a failed one do not run" {
            let result = one (fun t f -> f |> t.NotBlank "blank" |> t.MinLen 3 "short") ""
            Expect.equal result (Error [ "blank" ]) "one error per value"
        }

        test "TestOnlySome and TestOnlyOk" {
            let check value =
                all (fun (t: Validator<string>) -> t.TestOnlySome "nick" value [ t.NotBlank "blank" ])

            Expect.equal (check None) (Ok None) "None is not checked"
            Expect.equal (check (Some "al")) (Ok(Some "al")) "Some is checked"
            Expect.equal (check (Some "")) (Error(Map [ ("nick", [ "blank" ]) ])) "a failed Some"

            let checkOk (value: Result<string, int>) =
                all (fun (t: Validator<string>) -> t.TestOnlyOk "nick" value [ t.NotBlank "blank" ])

            Expect.equal (checkOk (Error 1)) (Ok(Error 1)) "Error is not checked"
            Expect.equal (checkOk (Ok "")) (Error(Map [ ("nick", [ "blank" ]) ])) "a failed Ok"
        }

        test "single reports a name other than its own" {
            let result = single (fun (t: Validator<string>) -> t.Test "x" "" |> t.NotBlank "blank" |> t.End)
            Expect.equal result (Error [ "blank" ]) "the errors of every name"
        }

        testAsync "async rules" {
            let isFree (name: string) = async { return name <> "taken" }

            let check name =
                allAsync (fun (t: Validator<string>) ->
                    t.TestAsync "name" name |> t.IsValidAsync isFree "taken" |> t.EndAsync)

            let! free = check "alice"
            let! taken = check "taken"
            Expect.equal free (Ok "alice") "IsValidAsync passes"
            Expect.equal taken (Error(Map [ ("name", [ "taken" ]) ])) "IsValidAsync refuses"

            let! first =
                fastAsync (fun (t: Validator<string>) ->
                    async {
                        let a = t.Test "a" "" |> t.NotBlank "blank" |> t.End
                        let b = t.Test "b" "" |> t.NotBlank "blank" |> t.End
                        return a, b
                    })

            Expect.equal first (Error(Map [ ("a", [ "blank" ]) ])) "fastAsync stops"

            let! one =
                singleAsync (fun (t: Validator<string>) -> t.TestOne "" |> t.ToAsync |> t.IsValidAsync isFree "taken" |> t.EndAsync)

            Expect.equal one (Ok "") "ToAsync and singleAsync"

            let! optional =
                allAsync (fun (t: Validator<string>) ->
                    t.TestOnlySomeAsync "name" (Some "taken") [ t.IsValidAsync isFree "taken" ])

            Expect.equal optional (Error(Map [ ("name", [ "taken" ]) ])) "TestOnlySomeAsync"

            let! skipped =
                allAsync (fun (t: Validator<string>) ->
                    t.TestOnlyOkAsync "name" (Error 1: Result<string, int>) [ t.IsValidAsync isFree "taken" ])

            Expect.equal skipped (Ok(Error 1)) "TestOnlyOkAsync skips an Error"
        }
    ]

let builderTests =
    testList "validation builder" [
        test "and! collects every field" {
            let form (name: string) (city: string) : Result<ShortString * ShortString, FieldErrors<ModelError>> =
                fieldValidation {
                    let! name = name |> ValueLens.TryCreate |> field "name"
                    and! city = city |> ValueLens.TryCreate |> field "city"
                    return name, city
                }

            Expect.equal (form "" "") (Error(Map [ "city", [ EmptyString ]; "name", [ EmptyString ] ])) "both"

            match form "Ann" "Oslo" with
            | Ok(name, city) -> Expect.equal (ValueLens.Value name, ValueLens.Value city) ("Ann", "Oslo") "values"
            | Error errors -> failtestf "unexpected %A" errors
        }

        test "let! after the fields runs only when they passed" {
            let mutable ran = false

            let check a b =
                fieldValidation {
                    let! a = Ok a |> field "a"
                    and! b = (if b > 0 then Ok b else Error [ "positive" ]) |> field "b"

                    let! sum =
                        ran <- true
                        (if a + b < 10 then Ok(a + b) else Error [ "too big" ]) |> field "sum"

                    return sum
                }

            Expect.equal (check 1 0) (Error(Map [ ("b", [ "positive" ]) ])) "b failed"
            Expect.isFalse ran "the dependent rule did not run"
            Expect.equal (check 4 9) (Error(Map [ ("sum", [ "too big" ]) ])) "the dependent rule"
            Expect.equal (check 1 2) (Ok 3) "all passed"
        }

        test "a rule chain from all is a field" {
            let phone (text: string) =
                all (fun (t: Validator<string>) -> t.Test "phone" text |> t.NotBlank "blank" |> t.IsDigit "digits" |> t.End)

            let result =
                fieldValidation {
                    let! phone = phone "x1"
                    and! name = Error [ "blank" ] |> field "name"
                    return phone, name
                }

            Expect.equal result (Error(Map [ "name", [ "blank" ]; "phone", [ "digits" ] ])) "merged"
        }

        test "an empty error list stays an Error, and names merge in order" {
            Expect.equal (Error [] |> field "x" : Result<int, FieldErrors<string>>) (Error(Map [ ("x", []) ])) "Error []"

            let merged = mergeFieldErrors (Map [ "x", [ "a" ] ]) (Map [ "x", [ "b" ]; "y", [ "c" ] ])
            Expect.equal merged (Map [ "x", [ "a"; "b" ]; "y", [ "c" ] ]) "first then second"
        }

    ]

let tests =
    testList "model" [
        test "Trim works with a non-string error type" {
            let result: Result<string, Map<string, ModelError list>> =
                all (fun t -> t.Test "name" "  Ann  " |> t.Trim |> t.NotBlank EmptyString |> t.End)

            Expect.equal result (Ok "Ann") "the value is trimmed before NotBlank"

            let blank: Result<string, Map<string, ModelError list>> =
                all (fun t -> t.Test "name" "   " |> t.Trim |> t.NotBlank EmptyString |> t.End)

            Expect.equal blank (Error(Map [ "name", [ EmptyString ] ])) "a trimmed blank fails NotBlank"
        }

        test "a key tested twice keeps both errors" {
            let result: Result<string, Map<string, string list>> =
                all (fun t ->
                    let first = t.Test "x" "" |> t.NotBlank "blank" |> t.End
                    t.Test "x" "aaaaaa" |> t.MaxLen 3 "too long" |> t.End |> ignore
                    first)

            Expect.equal result (Error(Map [ "x", [ "blank"; "too long" ] ])) "errors are appended in order"
        }

        test "all reports every field and fast stops at the first" {
            let check mode : Result<string * string, Map<string, string list>> =
                mode (fun (t: Validator<string>) ->
                    let a = t.Test "a" "" |> t.NotBlank "a blank" |> t.End
                    let b = t.Test "b" "" |> t.NotBlank "b blank" |> t.End
                    a, b)

            Expect.equal (check all) (Error(Map [ "a", [ "a blank" ]; "b", [ "b blank" ] ])) "all"
            Expect.equal (check fast) (Error(Map [ "a", [ "a blank" ] ])) "fast"
        }

        test "To records its error and writes nothing" {
            let previous = Console.Out
            use captured = new StringWriter()
            Console.SetOut captured

            let result: Result<decimal, Map<string, string list>> =
                try
                    all (fun t -> t.Test "amount" "ten" |> t.To Decimal.Parse "not a number" |> t.End)
                finally
                    Console.SetOut previous

            Expect.equal result (Error(Map [ "amount", [ "not a number" ] ])) "the parse failure is the field's error"
            Expect.equal (captured.ToString()) "" "nothing is printed"
        }

        test "Field records a validated value's errors and follows the mode" {
            let form check mode : Result<ShortString * ShortString, Map<string, ModelError list>> =
                mode (fun (t: Validator<ModelError>) ->
                    let name = check |> fst |> ValueLens.TryCreate |> t.Field "name"
                    let city = check |> snd |> ValueLens.TryCreate |> t.Field "city"
                    name, city)

            Expect.equal (form ("", "") all) (Error(Map [ "city", [ EmptyString ]; "name", [ EmptyString ] ])) "all"
            Expect.equal (form ("", "") fast) (Error(Map [ "name", [ EmptyString ] ])) "fast stops after the first"

            let twoErrors: Result<ShortString, Map<string, ModelError list>> =
                fast (fun t -> (Error [ EmptyString; TooLongString ] : Result<ShortString, _>) |> t.Field "name")

            Expect.equal twoErrors (Error(Map [ "name", [ EmptyString ] ])) "fast keeps one error"

            match form ("Ann", "Oslo") all with
            | Ok(name, city) -> Expect.equal (ValueLens.Value name, ValueLens.Value city) ("Ann", "Oslo") "values"
            | Error e -> failtestf "unexpected %A" e
        }

        test "Field fails on an Error with no errors" {
            let result: Result<ShortString, Map<string, ModelError list>> =
                all (fun t -> (Error [] : Result<ShortString, ModelError list>) |> t.Field "name")

            Expect.equal result (Error(Map [ "name", [] ])) "an empty error list still fails"
        }

        test "a composed validated lens validates on set and map" {
            let holderName_ = Lens.toValidated name_ >-> ShortString.Value_
            let holder = { Name = short "Ann"; Tags = Map.empty }

            Expect.equal (holder ^. holderName_) "Ann" "get"
            Expect.equal (Optic.set holderName_ "" holder) (Error [ EmptyString ]) "a blank name is refused"

            let renamed = Optic.map holderName_ (fun s -> s + " Lee") holder |> Result.value
            Expect.equal (ValueLens.Value renamed.Name) "Ann Lee" "map runs the validation and sets"
        }

        test "a validated prism leaves the value when the outer prism misses" {
            // A validated prism from ShortString to its text: setting runs ShortString's rules.
            let text_: ValidatedPrism<ShortString, string, ModelError list> =
                (fun s -> Some(ValueLens.Value s)), (fun text _ -> ValueLens.TryCreate text)

            let tag_ key = tags_ >-> Map.key_ key >?> text_
            let holder = { Name = short "Ann"; Tags = Map [ "role", short "owner" ] }

            Expect.equal (Optic.set (tag_ "missing") "x" holder) (Ok holder) "a missing key is a no-op"
            Expect.equal (Optic.set (tag_ "role") "" holder) (Error [ EmptyString ]) "a blank tag is refused"

            let updated = Optic.set (tag_ "role") "admin" holder |> Result.value
            Expect.equal (holder ^. tag_ "role") (Some "owner") "get"
            Expect.equal (updated ^. tag_ "role") (Some "admin") "a present key is set"
        }

        test "IsValid detects a value that skipped its constructor" {
            // Deserializers build the private case directly, as this does.
            let case =
                Microsoft.FSharp.Reflection.FSharpType.GetUnionCases(typeof<ShortString>, BindingFlags.Public ||| BindingFlags.NonPublic) |> Array.head

            let bypass =
                Microsoft.FSharp.Reflection.FSharpValue.MakeUnion(case, [| box "" |], BindingFlags.Public ||| BindingFlags.NonPublic) :?> ShortString

            Expect.isTrue (short "Ann").IsValid "a constructed value is valid"
            Expect.isFalse bypass.IsValid "a blank value built without the constructor is not"
        }

        ruleTests
        builderTests
        mapBindTests
    ]
