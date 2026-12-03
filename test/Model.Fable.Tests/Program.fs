module Program

// Runs under Node after Fable compiles it. A failed check throws, and Node exits with an error.

open FCQRS.Model.Data
open FCQRS.Model.FreeMonad
open FCQRS.Model.Validation

let mutable private failures = 0

let private check (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then
        printfn "ok   %s" name
    else
        failures <- failures + 1
        printfn "FAIL %s: expected %A, got %A" name expected actual

type Instruction =
    | Log of string
    | Find of int

let private handle (instruction: Instruction) : obj | null =
    match instruction with
    | Log _ -> box ()
    | Find id -> box (if id > 0 then Some $"item-{id}" else None)

let private log text : Free<Instruction, unit> = Eff.perform (Log text)
let private find id : Free<Instruction, string option> = Eff.perform (Find id)

let rec private nested depth : Free<Instruction, int> =
    free {
        if depth = 0 then
            return 0
        else
            let! below = nested (depth - 1)
            do! log "level"
            return below + 1
    }

let private count () =
    free {
        let mutable found = 0

        for id in [ 1; 0; 2 ] do
            let! item = find id

            if item.IsSome then
                found <- found + 1

        let! recovered =
            free {
                try
                    failwith "thrown by the program"
                    return ""
                with error ->
                    return error.Message
            }

        return found, recovered
    }

let private need ids =
    freeResult {
        for id in ids do
            let! item = liftFree (find id)

            do!
                match item with
                | Some _ -> Ok()
                | None -> Error $"{id} is missing"

        return "all found"
    }

check "unit, None and Some answers" (Free.run handle (count ())) (2, "thrown by the program")
check "a second run starts afresh" (Free.run handle (count ())) (2, "thrown by the program")
check "nested binds" (Free.run handle (nested 2000)) 2000
check "freeResult, every item" (Free.run handle (need [ 1; 2 ])) (Ok "all found")
check "freeResult, the first Error" (Free.run handle (need [ 1; 0; 2 ])) (Error "0 is missing")

match ValueLens.TryCreate<ShortString, _, _> "Ada" with
| Ok name -> check "ShortString.ToString" (name.ToString()) "Ada"
| Error errors -> check "ShortString.TryCreate" (Error errors) (Ok())

let private form (name: string) (city: string) : Result<string * string, FieldErrors<ModelError>> =
    fieldValidation {
        let! name = name |> ValueLens.TryCreate<ShortString, _, _> |> field "name"
        and! city = city |> ValueLens.TryCreate<ShortString, _, _> |> field "city"
        return name.ToString(), city.ToString()
    }

check "validation, every field" (form "" "") (Error(Map [ "city", [ EmptyString ]; "name", [ EmptyString ] ]))
check "validation, Ok" (form "Ann" "Oslo") (Ok("Ann", "Oslo"))

let private trimmed: Result<string, Map<string, ModelError list>> =
    all (fun t -> t.Test "name" " Ann " |> t.Trim |> t.NotBlank EmptyString |> t.End)

check "Trim with a union error" trimmed (Ok "Ann")

let private ann: ShortString = ValueLens.TryCreate "Ann" |> Result.value
check "ValueLens.Map" (ann |> ValueLens.Map(fun s -> s + "!") |> Result.map ValueLens.Value) (Ok "Ann!")
check "ValueLens.Map refused" (ann |> ValueLens.Map(fun _ -> "")) (Error [ EmptyString ])
check "ValueLens.Bind" (ann |> ValueLens.Bind(fun s -> Ok(s.ToUpper())) |> Result.map ValueLens.Value) (Ok "ANN")

async {
    let! viaAsync = Free.runAsync (fun instruction -> async { return handle instruction }) (count ())
    check "runAsync" viaAsync (2, "thrown by the program")

    if failures > 0 then
        failwith $"{failures} Fable checks failed"
}
|> Async.StartImmediate
