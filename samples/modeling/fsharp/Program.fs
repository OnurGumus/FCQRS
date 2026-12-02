open FCQRS.Model.Data
open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators
open Account
open Opening
open OpenAccount
open AccountOptics

let taken (email: Email) = ValueLens.Value email = "bob@example.com"

let attempts: UnvalidatedOpening list =
    [ { Holder = " Alice "; Email = "alice@example.com"; Deposit = "1200" }
      { Holder = ""; Email = "alice"; Deposit = "-5" }
      { Holder = "Bob"; Email = "bob@example.com"; Deposit = "50" } ]

for input in attempts do
    match openAccount taken input with
    | Ok opened ->
        let (ResultValue holder) = opened.Holder
        printfn "Opened for %s with a bonus of %M" holder opened.Bonus
    | Error errors -> printfn "Refused: %A" (Map.toList errors)

let alice =
    { Holder = ValueLens.TryCreate "Alice" |> Result.value
      Contact =
        { Email = ValueLens.TryCreate "alice@example.com" |> Result.value
          Phone = None }
      Balance = 0m }

let emailText_ = Lens.toValidated (contact_ >-> email_) >-> Email.Value_

match Optic.set emailText_ "alice@new.example" alice with
| Ok changed -> printfn "New email: %s" (changed ^. emailText_)
| Error errors -> printfn "Refused: %A" errors

printfn "Bad email: %A" (Optic.set emailText_ "alice" alice |> Result.map ignore)
