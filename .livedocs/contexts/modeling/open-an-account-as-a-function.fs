// include: samples/modeling/fsharp/Account.fs
// include: samples/modeling/fsharp/Opening.fs
module OpenAccount =
    open FCQRS.Model.Data
    open Account
    open Opening
    // snippet: 1
    // snippet: 2
open FCQRS.Model.Data
open Account
open Opening
open OpenAccount
// snippet: 3
