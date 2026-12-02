module rec FCQRS.Model.Data


open System
open FCQRS.Model.Validation
open FCQRS.Model.Aether

/// Interface for messages that carry a Correlation ID (CID).
type IMessageWithCID =
    /// Gets the Correlation ID associated with the message.
    abstract member CID : CID

/// Interface for messages with common properties shared by Commands and Events.
type IMessage =
    inherit IMessageWithCID
    /// Gets the unique identifier for the message.
    abstract Id : MessageId
    /// Gets the timestamp when the message was created.
    abstract CreationDate : DateTime
    /// Gets the optional identifier for the actor that sent/generated the message.
    abstract Sender : AggregateId option
    /// Gets the metadata associated with the message.
    abstract Metadata : Map<string, string>

/// Helper types for ValueLens for static resolution
type ValueLensResultType<'Wrapped, 'Inner, 'Error
    when 'Wrapped: (static member Value_: (('Wrapped -> 'Inner) * ('Inner -> 'Wrapped -> Result<'Wrapped, 'Error>)))> =
    'Wrapped

/// Helper types for ValueLens for static resolution
type ValueLensType<'Wrapped, 'Inner
    when 'Wrapped: (static member Value_: (('Wrapped -> 'Inner) * ('Inner -> 'Wrapped -> 'Wrapped)))> = 'Wrapped

type ValueLens =
    /// Gets the inner value
    static member inline Value<'Wrapped, 'Inner, 'Error when ValueLensResultType<'Wrapped, 'Inner, 'Error>>
        (this: 'Wrapped)
        =
        fst 'Wrapped.Value_ this

    /// Gets the inner value
    static member inline Value<'Wrapped, 'Inner when ValueLensType<'Wrapped, 'Inner>>(this: 'Wrapped) =
        fst 'Wrapped.Value_ this

    /// Converts the inner value with ToString, for a type whose lens returns no Result. The types
    /// FCQRS.Model defines also override ToString, so `string value` works for every one of them.
    static member inline ToString<'Wrapped, 'Inner when 'Inner: not null and ValueLensType<'Wrapped, 'Inner>>(this: 'Wrapped) =
        (ValueLens.Value this).ToString()

    /// Reapplies validation rules, typical use case is after deserialization when you cannot trust the data.
    static member inline IsValidValue<'Wrapped, 'Inner, 'Error when ValueLensResultType<'Wrapped, 'Inner, 'Error>>
        (this: 'Wrapped)
        =
        (Optic.set 'Wrapped.Value_ (ValueLens.Value this) this).IsOk

    /// Creates a Result type depending the outcome of validation.
    /// The setter of Value_ receives Unchecked.defaultof<'Wrapped> as its second argument, so it
    /// must build the value from the inner value alone.
    static member inline TryCreate<'Wrapped, 'Inner, 'Error when ValueLensResultType<'Wrapped, 'Inner, 'Error>>
        (innerValue: 'Inner)
        =
        snd 'Wrapped.Value_ innerValue Unchecked.defaultof<'Wrapped>

    /// Creates a parent type whose lens returns no Result. Its constructor can still throw, as
    /// CID's does for '~'.

    static member inline Create<'Wrapped, 'Inner when ValueLensType<'Wrapped, 'Inner>>(innerValue: 'Inner) =
        snd 'Wrapped.Value_ innerValue Unchecked.defaultof<'Wrapped>

    /// Validates the inner value, returning its errors, then creates the parent with Create.
    /// A parent constructor that throws, such as CID's for '~', still throws.

    static member inline CreateAsResult v =
        v |> ValueLens.TryCreate |> Result.map ValueLens.Create


let inline (|ResultValue|) x = ValueLens.Value<_, _, _> x

let inline (|Value|) x = ValueLens.Value<_, _> x


[<RequireQualifiedAccessAttribute>]
module Result =
    let inline valueOrErrorList e =
        match e with
        | Ok x -> x
        | Error x ->
            let errors = x |> List.map (fun x -> x |> string) |> String.concat ", "

            invalidOp errors

    let inline value e =
        match e with
        | Ok x -> x
        | Error x -> invalidOp (x |> string)

 /// Used to for queries
type Predicate =
    | Greater of string * IComparable
    | GreaterOrEqual of string * IComparable
    | Smaller of string * IComparable
    | SmallerOrEqual of string * IComparable
    | Equal of string * obj
    | NotEqual of string * obj
    | And of Predicate * Predicate
    | Or of Predicate * Predicate
    | Not of Predicate

type ModelError =
    | EmptyString
    | TooLongString
    | InvalidEmail
    | InvalidUrl
    | InvalidGuid
    | MustBeNonNegative
    | OtherError of ShortString
/// Aggregate Version
type Version =
    private
    | Version of int64

    static member Value_ =
        (fun (Version v) -> v), (fun v _ -> if v >= 0L then Ok(Version v) else Error MustBeNonNegative)

    static member Zero = Version 0L
    override this.ToString() = (ValueLens.Value this).ToString()

/// Validated non-blank string up to 255 chars inclusive.
type ShortString =
    private
    | ShortString of string

    static member Value_ =
        (fun (ShortString s) -> s),
        (fun (s: string) _ ->
            single (fun t ->
                t.TestOne s
                |> t.NotBlank EmptyString
                |> t.MaxLen 255 TooLongString
                |> t.Map ShortString
                |> t.End))

    member this.IsValid = ValueLens.IsValidValue this
    override this.ToString() = ValueLens.Value this

/// Represents any string at least 1 chars
type LongString =
    private
    | LongString of string

    static member Value_ =
        (fun (LongString s) -> s),
        (fun (s: string) _ -> single (fun t -> t.TestOne s |> t.NotBlank EmptyString |> t.Map LongString |> t.End))

    member this.IsValid = ValueLens.IsValidValue this
    override this.ToString() = ValueLens.Value this

/// CorrelationID for commands and Sagas.
/// A CID cannot contain '~'. FCQRS joins a CID to an aggregate ID with '~' to name sagas and
/// pub-sub topics, and reads the CID back from the text after the last '~', so a CID containing
/// one never reaches its saga. Creating such a CID throws ArgumentException; the constructor
/// throws instead of returning an error so that FCQRS releases built against the previous
/// signature keep working. Deserialization does not run this check, so IsValid reports it for
/// a CID read from a message.
type CID =
    private
    | CID of ShortString

    /// The separator FCQRS core defines as CID_Separator in Common.fs. This package ships
    /// separately from the core, so change both together.
    static member private ContainsSeparator(ShortString s) =
        not (isNull (box s)) && s.Contains "~"

    static member Value_ =
        (fun (CID v) -> v),
        (fun (v: ShortString) _ ->
            if not (isNull (box v)) && CID.ContainsSeparator v then
                invalidArg "value" "A CID must not contain '~' (the FCQRS correlation separator)."

            CID v)

    member this.IsValid =
        let inner = ValueLens.Value this
        inner.IsValid && not (CID.ContainsSeparator inner)

    override this.ToString() = (ValueLens.Value this).ToString()

// Actor Id
type AggregateId =
    private
    | AggregateId of ShortString

    static member Value_ = (fun (AggregateId v) -> v), (fun v _ -> AggregateId v)
    member this.IsValid = (ValueLens.Value this).IsValid
    override this.ToString() = (ValueLens.Value this).ToString()

/// Message Id , generally not much use case.
type MessageId =
    private
    | MessageId of ShortString

    static member Value_ = (fun (MessageId v) -> v), (fun v _ -> MessageId v)
    member this.IsValid = (ValueLens.Value this).IsValid
    override this.ToString() = (ValueLens.Value this).ToString()
