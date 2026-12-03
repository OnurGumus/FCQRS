/// Constrained value types and the `Value_` convention that makes them. A type has a private case
/// and a static member `Value_`: a getter that reads the inner value and a setter that makes the
/// type from it, returning `Result` when it can refuse. `ValueLens` creates and reads any such type,
/// and `Value_` is also a lens that `FCQRS.Model.Aether` composes.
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

/// <summary>
/// Creates, reads, and rechecks any type that has a static member `Value_`, so a constrained type
/// needs no `create` or `value` function of its own.
/// </summary>
/// <example>
/// <code lang="fsharp">
/// type Email =
///     private
///     | Email of string
///     static member Value_ =
///         (fun (Email address) -> address),
///         (fun (address: string) (_: Email) ->
///             if address.Contains "@" then Ok(Email address) else Error [ "not an email" ])
///
/// let email: Result&lt;Email, _&gt; = ValueLens.TryCreate "alice@example.com"
/// let text = email |> Result.map ValueLens.Value
/// </code>
/// </example>
/// <remarks>
/// A setter that returns <c>Result&lt;'Wrapped, 'Error&gt;</c> is used with <c>TryCreate</c>; one that
/// cannot refuse, such as a wrapper that reuses another type's rules, returns <c>'Wrapped</c> and is
/// used with <c>Create</c> or <c>CreateAsResult</c>. The setter's second argument is the current
/// value, which <c>TryCreate</c> and <c>Create</c> pass as <c>Unchecked.defaultof</c>. A serializer
/// builds the private case without the setter: check such data with <c>IsValidValue</c>.
/// </remarks>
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

    /// Applies f to the inner value and makes the type from the result, which runs its rules again:
    /// `balance |> ValueLens.Map (fun amount -> amount - 30m)`.
    static member inline Map<'Wrapped, 'Inner, 'Error when ValueLensResultType<'Wrapped, 'Inner, 'Error>>
        (f: 'Inner -> 'Inner)
        (this: 'Wrapped)
        : Result<'Wrapped, 'Error> =
        snd 'Wrapped.Value_ (f (fst 'Wrapped.Value_ this)) this

    /// Applies f, which can refuse, to the inner value, and makes the type from its Ok result, which
    /// runs its rules; f's errors are returned as they are. For a type whose inner value is a record,
    /// it changes a constrained field, and the record's rule runs after the field's:
    /// `account |> ValueLens.Bind (fun data ->
    ///     ValueLens.TryCreate text |> Result.map (fun email -> { data with Email = email }))`.
    static member inline Bind<'Wrapped, 'Inner, 'Error when ValueLensResultType<'Wrapped, 'Inner, 'Error>>
        (f: 'Inner -> Result<'Inner, 'Error>)
        (this: 'Wrapped)
        : Result<'Wrapped, 'Error> =
        f (fst 'Wrapped.Value_ this) |> Result.bind (fun inner -> snd 'Wrapped.Value_ inner this)


/// Reads the inner value of a type whose `Value_` setter returns a Result:
/// `let (ResultValue text) = email`.
let inline (|ResultValue|) x = ValueLens.Value<_, _, _> x

/// Reads the inner value of a type whose `Value_` setter returns the type directly:
/// `let (Value inner) = aggregateId`.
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

/// Why one of FCQRS.Model's own types refused a value.
type ModelError =
    /// The string is null, empty, or white space.
    | EmptyString
    /// The string is longer than the type allows.
    | TooLongString
    /// The string is not an email address.
    | InvalidEmail
    /// The string is not an http or https URL.
    | InvalidUrl
    /// The string is not a GUID.
    | InvalidGuid
    /// The number is below zero.
    | MustBeNonNegative
    /// Any other reason.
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
