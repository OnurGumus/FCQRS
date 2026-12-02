(**
---
title: 4. Change nested state with lenses
category: Domain modeling
categoryindex: 5
index: 4
---
*)
(*** hide ***)
#r "nuget: FCQRS.Model, 6.2.0"
#load "../../samples/modeling/fsharp/Account.fs"
#load "../../samples/modeling/fsharp/AccountOptics.fs"

open FCQRS.Model.Data
open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators
open Account
open AccountOptics

let check label actual expected =
    if actual <> expected then
        failwithf "%s: expected %A, got %A" label expected actual

(**
# Step 4: Change nested state with lenses

An open account holds its holder, a contact record, and a balance. Changing the email address means
copying the account with a new contact, and copying the contact with a new address. This step
writes that change once, as a lens, and makes it run the address's rules from
[step 1](values-that-are-always-valid.html).

<!-- sample: modeling/fsharp Account.fs account -->
```fsharp
type Contact = { Email: Email; Phone: string option }

type Account =
    { Holder: HolderName
      Contact: Contact
      Balance: decimal }
```

## A lens is a getter and a setter

A **lens** is a pair of functions: one reads a part of a value, the other returns a copy of the
value with that part replaced. `Lens<Account, Contact>` reads and replaces an account's contact.

<!-- sample: modeling/fsharp AccountOptics.fs lenses -->
```fsharp
let holder_: Lens<Account, HolderName> =
    (fun account -> account.Holder),
    (fun holder account -> { account with Holder = holder })

let contact_: Lens<Account, Contact> =
    (fun account -> account.Contact),
    (fun contact account -> { account with Contact = contact })

let email_: Lens<Contact, Email> =
    (fun contact -> contact.Email),
    (fun email contact -> { contact with Email = email })

let phone_: Lens<Contact, string option> =
    (fun contact -> contact.Phone),
    (fun phone contact -> { contact with Phone = phone })
```

`>->` chooses how to join two optics from the type of the one on its right: a lens, a prism, or a
validated lens. A lens bound to a name has a type, so it joins with or without an annotation. One
written inline, as a pair of lambdas inside the `>->` expression, has no type yet, and the compiler
refuses it with FS0043. Bind each optic to a name first, as above.

`>->` joins two lenses into one that reaches through both. `^.` from `FCQRS.Model.Aether.Operators`
reads with a lens, and `Optic.set` and `Optic.map` replace or transform the part:
*)

let alice =
    { Holder = ValueLens.TryCreate "Alice" |> Result.value
      Contact =
        { Email = ValueLens.TryCreate "alice@example.com" |> Result.value
          Phone = None }
      Balance = 0m }

let accountEmail_ = contact_ >-> email_
let address = alice ^. accountEmail_

let cleared = Optic.map contact_ (fun c -> { c with Phone = None }) alice

(*** hide ***)
check "address" (ValueLens.Value address) "alice@example.com"
check "cleared" cleared alice

(**
## Run the rules on every change

A plain lens replaces an `Email` with another `Email`, which already passed its rules. A change that
starts from text needs those rules on the way in. `Email.Value_` from step 1 is a validated lens from
`Email` to its text, so joining it to `accountEmail_` gives a lens from an account to its address as
text, whose setter returns a `Result`.

Both sides of `>->` must return a `Result` to be joined, so `Lens.toValidated` first lifts the plain
lens into a validated lens that always succeeds:
*)

let emailText_ = Lens.toValidated accountEmail_ >-> Email.Value_
let holderText_ = Lens.toValidated holder_ >-> HolderName.Value_

let moved = Optic.set emailText_ "alice@new.example" alice
let broken = Optic.set emailText_ "alice" alice
let shouted = Optic.map holderText_ (fun name -> name.ToUpperInvariant()) alice

(*** hide ***)
check "moved" (moved |> Result.map (fun a -> a ^. emailText_)) (Ok "alice@new.example")
check "broken" broken (Error [ NotAnEmail ])
check "shouted" (shouted |> Result.map (fun a -> a ^. holderText_)) (Ok "ALICE")

(**
`moved` is `Ok` with the new address. `broken` is `Error [NotAnEmail]`, and `alice` is unchanged:
a lens returns a new value and never modifies the one it was given. `shouted` reads the name, makes it
upper case, and writes it back through `HolderName`'s rules.

`Lens.toAsyncValidated` and `AsyncValidatedLens` do the same for a rule that returns `Async`.

## Optional parts: prisms

A **prism** reads a part that may be absent and returns an option. `Option.value_` is a prism from an
option to its value, so joining it to `phone_` reads the phone number if there is one:
*)

let accountPhone_ = contact_ >-> phone_ >-> Option.value_

let noPhone = alice ^. accountPhone_
let stillNone = Optic.set accountPhone_ "5550100" alice

let withPhone = Optic.set (contact_ >-> phone_) (Some "5550100") alice
let international = Optic.map accountPhone_ (fun p -> "+47" + p) withPhone

(*** hide ***)
check "noPhone" noPhone None
check "stillNone" stillNone alice
check "international" (international ^. accountPhone_) (Some "+475550100")

(**
Setting through a prism changes a value only where the part is present. `stillNone` is `alice`
unchanged, and nothing reports that the set did nothing. To add a phone number, set the option itself
with `contact_ >-> phone_`, as `withPhone` does. The same rule holds for a validated prism: it returns
`Ok` with the value unchanged when the part is absent.

FCQRS.Model also has prisms for `Result` (`Result.ok_`, `Result.error_`), lists (`List.head_`,
`List.pos_`), and maps (`Map.key_`, and the lens `Map.value_`, which adds or removes a key).

## What comes next

These four steps used nothing but FCQRS.Model. An FCQRS aggregate stores events such as
`AccountOpened` and rebuilds its state from them after a restart: the
[CQRS tutorial](../tutorial/open-an-account.html) builds one for this bank. A process that calls
other services and must continue after a crash is a [workflow](../workflow-tutorial/place-an-order.html).
[Free programs](../concepts/free-programs.html), also in FCQRS.Model, describe a process as data that
an interpreter runs.
*)
