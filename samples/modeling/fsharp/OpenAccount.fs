module OpenAccount

open FCQRS.Model.Data
open Account
open Opening

// docs:event
/// What opening an account produces. It holds only validated values.
type AccountOpened =
    { Holder: HolderName
      Email: Email
      Deposit: Amount
      Bonus: decimal }

/// A deposit of 1000 or more earns a bonus of 10.
let addBonus (opening: ValidatedOpening) : AccountOpened =
    let (ResultValue deposit) = opening.Deposit

    { Holder = opening.Holder
      Email = opening.Email
      Deposit = opening.Deposit
      Bonus = if deposit >= 1000m then 10m else 0m }
// docs:end

// docs:workflow
/// Refuses an email address that another account already uses.
let checkEmail (emailTaken: Email -> bool) (opening: ValidatedOpening) =
    if emailTaken opening.Email then
        Error(Map [ ("email", [ EmailTaken ]) ])
    else
        Ok opening

/// Opening an account: unchecked input in, an event or every error out.
let openAccount emailTaken input =
    validate input
    |> Result.bind (checkEmail emailTaken)
    |> Result.map addBonus
// docs:end
