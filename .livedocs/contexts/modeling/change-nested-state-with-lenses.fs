// include: samples/modeling/fsharp/Account.fs
// The page shows the account records from Account.fs; this copy keeps the included module whole.
module Shown =
    open Account
    // snippet: 1
module AccountOptics =
    open FCQRS.Model.Aether
    open Account
    open Shown
    // snippet: 2
open FCQRS.Model.Data
open FCQRS.Model.Aether
open FCQRS.Model.Aether.Operators
open Account
open Shown
open AccountOptics
// snippet: 3
// snippet: 4
// snippet: 5
