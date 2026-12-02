module ModelTests

// FCQRS.Model on its own: constrained values, the validation builder, and validated optics.

open System
open System.IO
open System.Reflection
open Expecto
open FCQRS.Model.Data
open FCQRS.Model.Validation
open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators

type Holder = { Name: ShortString; Tags: Map<string, ShortString> }

let private name_: Lens<Holder, ShortString> = (fun h -> h.Name), (fun n h -> { h with Name = n })
let private tags_: Lens<Holder, Map<string, ShortString>> = (fun h -> h.Tags), (fun t h -> { h with Tags = t })

let private short (s: string) : ShortString = ValueLens.TryCreate s |> Result.value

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
    ]
