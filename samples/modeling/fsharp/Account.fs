module Account

open FCQRS.Model.Validation

// docs:errors
/// Why a value was refused.
type AccountError =
    | Blank
    | TooLong of limit: int
    | NotAnEmail
    | NotANumber
    | NotPositive
    | EmailTaken
// docs:end

// docs:holder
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
// docs:end

// docs:email-amount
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
// docs:end

// docs:account
type Contact = { Email: Email; Phone: string option }

type Account =
    { Holder: HolderName
      Contact: Contact
      Balance: decimal }
// docs:end
