module AccountOptics

open FCQRS.Model.Aether
open Account

// docs:lenses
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
// docs:end
