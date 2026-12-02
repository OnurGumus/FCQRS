module Opening

open System
open System.Globalization
open FCQRS.Model.Data
open FCQRS.Model.Validation
open Account

// docs:types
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
// docs:end

// docs:field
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
// docs:end

// docs:validate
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
// docs:end
