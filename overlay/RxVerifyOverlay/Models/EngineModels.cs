using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RxVerifyOverlay.Models;

/// <summary>
/// C# mirror of rx-verify's src/types.ts. These are plain data classes so
/// they round-trip through System.Text.Json exactly the same shape the
/// TypeScript engine (called as a subprocess, see Engine/EngineClient.cs)
/// expects on stdin and produces on stdout. Keep this file in sync with
/// types.ts by hand — there is no codegen for v0.
/// </summary>

public sealed class Address
{
    public string? Street { get; set; }
    public string? Unit { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

public sealed class Prescriber
{
    public string? Name { get; set; }
    public string? Npi { get; set; }
    /// <summary>Prescriber's office phone. Added per Will's live-test feedback so it's its own compared/displayed field.</summary>
    public string? Phone { get; set; }
    /// <summary>Prescriber's office address. Entered side is one combined string (Street only); source is split into components — same shape as PatientAddress.</summary>
    public Address? Address { get; set; }
}

public sealed class DrugDescriptor
{
    /// <summary>Raw display name, e.g. "Clindamycin Phosp 1% Lotion".</summary>
    public string? Name { get; set; }
    /// <summary>NDC code if known (10 or 11 digit, any common format).</summary>
    public string? Ndc { get; set; }
}

/// <summary>
/// One side of the comparison (source e-script or technician-entered
/// data). Matches PrescriptionRecord in types.ts. All fields optional —
/// the UIA reader is defensive about missing/blank fields (see
/// Uia/FieldReader.cs) and the engine treats "not provided" as yellow,
/// never a mismatch.
/// </summary>
public sealed class PrescriptionRecord
{
    public string? PatientName { get; set; }
    public string? PatientDOB { get; set; }
    public Address? PatientAddress { get; set; }
    public Prescriber? Prescriber { get; set; }
    public string? DateWritten { get; set; }

    /// <summary>
    /// Mirrors types.ts PrescriptionRecord.availableDate. ENTERED side: the
    /// available-for-fill date shown in PioneerRx (see FieldMap.
    /// EnteredAvailableDateId); null = control NOT FOUND (no comparison), "" =
    /// found but empty. The source side is derived by the engine
    /// (Available label / notes / sig), so the C# source never sets it.
    /// </summary>
    public string? AvailableDate { get; set; }

    /// <summary>
    /// ENTERED-side only. Mirrors types.ts PrescriptionRecord.expirationDate:
    /// PioneerRx's "Expire" field (uxExpirationDate). Used by the engine to
    /// calculate a Schedule II written date (Expire - 90 days) when
    /// PioneerRx's written date is blank.
    /// </summary>
    public string? ExpirationDate { get; set; }

    /// <summary>
    /// SOURCE-side only. Mirrors types.ts PrescriptionRecord.notes: the
    /// e-script's note text, joined (see FieldReader.ReadSource). The engine
    /// only searches it for an available-for-fill / DNF date.
    /// </summary>
    public string? Notes { get; set; }

    public DrugDescriptor? Drug { get; set; }
    public string? Sig { get; set; }

    /// <summary>
    /// String or number in the TS engine (quantity is sometimes typed as
    /// "60" and sometimes 60). We always send it as a string from the
    /// overlay — the engine's normalize logic parses either.
    /// </summary>
    public string? Quantity { get; set; }
    public string? QuantityUnit { get; set; }
    public string? Refills { get; set; }

    /// <summary>
    /// SOURCE-side only. Mirrors types.ts PrescriptionRecord.refillsFromTotalFills:
    /// true when Refills above was read off a "Total fills: N" key (seen
    /// on responded renewal/refill-request e-scripts) rather than an
    /// ordinary "Refills (...)" key — see
    /// Parsing/EscriptTreeParser.cs ParseRefills. "Total fills" counts
    /// the initial fill PLUS refills, so the refill count that should be
    /// compared against what the technician entered is N-1 — the engine
    /// (rx-verify src/quantity/index.ts compareRefills), not this class,
    /// is the single source of truth for that adjustment; this flag only
    /// tells it to apply one. Never meaningfully set on the entered side.
    /// </summary>
    public bool? RefillsFromTotalFills { get; set; }
    // DaysSupply removed: per Will's live-test feedback, days supply is
    // no longer read, compared, or displayed anywhere — see FieldOrder
    // below and types.ts's matching removal.

    /// <summary>
    /// SOURCE-side only. Mirrors types.ts PrescriptionRecord.substitutionsNotAllowed:
    /// true when the e-script's MedicationPrescribed &gt; Substitutions
    /// indicator is NCPDP code 1 ("Substitution Not Allowed by
    /// Prescriber"); false for any other observed code; null when not
    /// provided. See Parsing/EscriptTreeParser.cs ParseSubstitutionsNotAllowed.
    /// </summary>
    public bool? SubstitutionsNotAllowed { get; set; }

    /// <summary>
    /// ENTERED-side only. Mirrors types.ts PrescriptionRecord.daw: whether
    /// PioneerRx's DAW checkbox (AutomationId uxDawCode) is checked. See
    /// Uia/FieldReader.cs.
    /// </summary>
    public bool? Daw { get; set; }
}

/// <summary>
/// One OCR-recognized word plus its on-screen bounding box (screen
/// pixels, origin top-left). Mirrors rx-verify's src/ocr/parseEscriptOcr.ts
/// OcrWord exactly (field-for-field, camelCase on the wire via
/// EngineClient's JsonSerializerOptions) — that TS module is what
/// actually turns a list of these into a PrescriptionRecord; this class
/// only exists to round-trip the same shape through JSON. See
/// Ocr/WindowsMediaOcrEngine.cs for how these are produced from
/// Windows.Media.Ocr's own OcrWord/BoundingRect.
/// </summary>
public sealed class OcrWord
{
    public string Text { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
}

/// <summary>Request body sent to verify-cli on stdin: { source, entered, skipDrugLookup }.</summary>
public sealed class VerifyCliRequest
{
    /// <summary>
    /// Latency fix (persistent engine process): required by verify-cli's
    /// --serve mode (see rx-verify src/cli.ts ServeRequest) so
    /// EngineClient can correlate this request to its response line on
    /// the shared stdin/stdout pipe. Ignored by one-shot mode (the
    /// default when --serve isn't passed), so this field being present
    /// is harmless there too — left blank ("") is never sent by
    /// EngineClient itself (it always assigns a real id before
    /// serializing), but a stray blank wouldn't break one-shot mode
    /// either way.
    /// </summary>
    public string Id { get; set; } = "";

    public PrescriptionRecord Source { get; set; } = new();
    public PrescriptionRecord Entered { get; set; } = new();

    /// <summary>
    /// See rx-verify src/engine/index.ts VerifyOptions.skipDrugLookup and
    /// src/cli.ts CliInput.skipDrugLookup. When true, verify-cli never
    /// constructs LocalNdcProvider (the expensive dataset load/gunzip)
    /// and the drug field comes back with ReasonCode ==
    /// PendingDrugLookupReasonCode instead of a real verdict. Used by
    /// EngineClient.VerifyFastAsync / OverlayViewModel.RefreshAsync to
    /// render every other field immediately without waiting on the drug
    /// lookup — see ViewModels/OverlayViewModel.cs RefreshAsync.
    /// </summary>
    public bool SkipDrugLookup { get; set; }
}

/// <summary>
/// VerifyOCR v1 request body: { ocr, entered, skipDrugLookup } — sent
/// instead of VerifyCliRequest whenever the SOURCE side came from OCR.
/// No Source property at all: src/cli.ts derives source from Ocr itself
/// (see src/ocr/parseEscriptOcr.ts) — parsing the label/value
/// association from raw OCR words is safety-critical enough to live in
/// the tested TS engine, not here. See Engine/EngineClient.cs
/// VerifyAsync(IReadOnlyList&lt;OcrWord&gt;, ...).
/// </summary>
public sealed class VerifyOcrCliRequest
{
    /// <summary>See VerifyCliRequest.Id above — same --serve correlation id.</summary>
    public string Id { get; set; } = "";

    public List<OcrWord> Ocr { get; set; } = new();
    public PrescriptionRecord Entered { get; set; } = new();

    /// <summary>Same meaning as VerifyCliRequest.SkipDrugLookup above.</summary>
    public bool SkipDrugLookup { get; set; }
}

/// <summary>Mirrors rx-verify src/engine/index.ts PENDING_DRUG_LOOKUP_REASON_CODE exactly — the drug FieldVerdict's ReasonCode when SkipDrugLookup was requested.</summary>
public static class ReasonCodes
{
    public const string PendingDrugLookup = "pending_lookup";
}

public enum VerdictStatus
{
    Green,
    Yellow,
    Red
}

public sealed class FieldVerdict
{
    public string Field { get; set; } = "";

    // Enum naming (camelCase "green"/"yellow"/"red") is configured on the
    // JsonSerializerOptions in Engine/EngineClient.cs, not per-property,
    // so both this converter and all the PascalCase-vs-camelCase property
    // mapping above stay in one place.
    public VerdictStatus Status { get; set; }

    public string ReasonCode { get; set; } = "";
    public string Explanation { get; set; } = "";
    public string? SourceValue { get; set; }
    public string? EnteredValue { get; set; }
}

public sealed class VerifySummary
{
    public int Green { get; set; }
    public int Yellow { get; set; }
    public int Red { get; set; }
    public int Total { get; set; }
}

/// <summary>
/// Response from verify-cli on stdout: either a VerifyResult, or (on a
/// bad-input / crash) an { "error": "..." } object — see EngineClient
/// for how the two are distinguished.
/// </summary>
public sealed class VerifyResult
{
    public List<FieldVerdict> Verdicts { get; set; } = new();
    public VerifySummary Summary { get; set; } = new();
    public string? Error { get; set; }

    /// <summary>
    /// Diagnostic-only (field report 2026-09, owner verbatim, twice —
    /// refill-approval "Total Fills" not being read on the OCR path):
    /// mirrors src/types.ts VerifyResult.refillsOcrRegionWords exactly —
    /// the ~40 OCR word tokens nearest any "fill"/"refill"-shaped text,
    /// already PHI-filtered TS-side (src/ocr/parseEscriptOcr.ts
    /// buildRefillsOcrRegionWords excludes every word claimed by a
    /// resolved patient/prescriber/drug/directions/note field before this
    /// ever reaches the wire). Only present when the OCR path was used
    /// AND refills came back unresolved; null otherwise. Threaded through
    /// unchanged (no further processing on this side) to
    /// OverlayViewModel -&gt; VerdictFieldInfo -&gt; Reporting/
    /// RxReportPayload.cs, same mechanical passthrough pattern as
    /// RefillsTotalFillsLabelSeen/Prefix below.
    /// </summary>
    public List<string>? RefillsOcrRegionWords { get; set; }

    /// <summary>
    /// Diagnostic-only (auto-diagnostic feature, 2026-09-15 — Will reports
    /// refills sometimes shows NO box color, neither red nor green):
    /// mirrors src/types.ts VerifyResult.refillsMissReason exactly — WHY
    /// the OCR extraction left refills unresolved (e.g. "no-value-paired",
    /// "validation-failed:not-numeric", "internal-error:label-anywhere-anchor"),
    /// the counterpart to RefillsOcrRegionWords' WHAT-OCR-saw. Only present
    /// when the OCR path was used AND refills came back unresolved; null
    /// otherwise. Threaded through unchanged to OverlayViewModel -&gt;
    /// VerdictFieldInfo -&gt; Diagnostics/AutoDiagnosticPolicy, same
    /// mechanical passthrough pattern as RefillsOcrRegionWords above.
    /// </summary>
    public string? RefillsMissReason { get; set; }
}

/// <summary>
/// FIXED FIELD ORDER — hard requirement from the pharmacist owner.
/// Mirrors FIELD_ORDER in types.ts exactly. The overlay renders rows in
/// THIS order always; it must never re-sort by severity. The engine
/// itself asserts this order in its own output, so this is a
/// belt-and-suspenders duplicate check on the C# side (see
/// ViewModels/OverlayViewModel.cs).
///
/// Per Will's live-test feedback round: "prescriber" is now FOUR
/// separate fields (name/NPI/phone/address), each with its own verdict
/// and display row, instead of one bundled field — a bundled field hid
/// which specific piece actually differed. "daysSupply" is REMOVED
/// entirely (not compared, not displayed, not in this list at all).
/// </summary>
public static class FieldOrder
{
    public static readonly IReadOnlyList<string> Fields = new[]
    {
        "patientName",
        "patientDOB",
        "patientAddress",
        "prescriberName",
        "prescriberNpi",
        "prescriberPhone",
        "prescriberAddress",
        "dateWritten",
        // Conditional: the engine only emits this verdict when the Rx or
        // PioneerRx shows an available-for-fill date (PopulateRows skips a
        // missing verdict).
        "availableDate",
        "quantity",
        "refills",
        "daw",
        "drug",
        "sig"
    };

    /// <summary>
    /// Human-readable label for each field, in fixed order, for the
    /// overlay UI. These are deliberately SHORT (no "Patient"/
    /// "Prescriber" prefix) — the category header the row lives under
    /// (see FieldCategories below, and MainWindow.xaml) already says
    /// "Patient"/"Prescriber"/"Rx", so repeating it on every row read as
    /// redundant clutter in the compact table.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> DisplayNames = new Dictionary<string, string>
    {
        ["patientName"] = "Name",
        ["patientDOB"] = "DOB",
        ["patientAddress"] = "Address",
        ["prescriberName"] = "Name",
        ["prescriberNpi"] = "NPI",
        ["prescriberPhone"] = "Phone",
        ["prescriberAddress"] = "Address",
        ["dateWritten"] = "Date Written",
        ["availableDate"] = "Available Date",
        ["drug"] = "Drug",
        ["sig"] = "Sig / Directions",
        ["quantity"] = "Quantity",
        ["refills"] = "Refills",
        ["daw"] = "DAW"
    };
}

/// <summary>
/// Groups the 13 FieldOrder.Fields into the 3 categories the overlay's
/// compact table displays (Patient / Prescriber / Rx), per Will's
/// spec: "Patient (name, DOB), Prescriber (name, NPI), Rx (drug,
/// quantity, days supply, refills, written date — whatever applies)" —
/// days supply has since been removed per the live-test feedback round,
/// and prescriber split into 4 fields (name/NPI/phone/address), all
/// mapped to the same Prescriber category here.
///   - "patientAddress" isn't in Will's 2-field Patient example, but it's
///     one of the fields the engine always returns and is clearly
///     patient-identity data, not Rx or Prescriber data — it's grouped
///     under Patient here as the only sensible home for it rather than
///     silently dropped from the compact view. Flag to Will if he'd
///     rather it live elsewhere or be hidden.
///   - "sig": folded INTO Rx per the pharmacist owner's follow-up request
///     (no longer its own top-level section). Within Rx, FieldOrder.Fields
///     now puts drug and sig LAST (after dateWritten/quantity/refills/daw)
///     since sig/directions (and drug) matching is inherently fuzzy
///     (wording/punctuation/abbreviation variance) — they sit at the
///     bottom of the Rx card rather than being pulled out of it. Note this
///     means a yellow sig verdict CAN now drag the Rx category header to
///     yellow/red via CategoryRollup.RollUp's worst-status-wins logic,
///     same as any other Rx field.
/// FieldOrder.Fields happens to already list all fields for one category
/// contiguously (patientName, patientDOB, patientAddress, prescriberName,
/// prescriberNpi, prescriberPhone, prescriberAddress, dateWritten,
/// quantity, refills, daw, drug, sig), so building each category's rows
/// by filtering FieldOrder.Fields through this map preserves the
/// pharmacist's required field order within each category.
/// </summary>
public static class FieldCategories
{
    public const string Patient = "Patient";
    public const string Prescriber = "Prescriber";
    public const string Rx = "Rx";

    /// <summary>Fixed category display order — Patient, then Prescriber, then Rx (sig now lives inline at the bottom of Rx; see doc above).</summary>
    public static readonly IReadOnlyList<string> Order = new[] { Patient, Prescriber, Rx };

    public static readonly IReadOnlyDictionary<string, string> CategoryByField = new Dictionary<string, string>
    {
        ["patientName"] = Patient,
        ["patientDOB"] = Patient,
        ["patientAddress"] = Patient,
        ["prescriberName"] = Prescriber,
        ["prescriberNpi"] = Prescriber,
        ["prescriberPhone"] = Prescriber,
        ["prescriberAddress"] = Prescriber,
        ["dateWritten"] = Rx,
        ["availableDate"] = Rx,
        ["drug"] = Rx,
        ["sig"] = Rx,
        ["quantity"] = Rx,
        ["refills"] = Rx,
        ["daw"] = Rx
    };

    /// <summary>
    /// Fields that stay VISIBLE in their category's row list (unlike sig,
    /// which was pulled into its own category above) but must NEVER move
    /// that category's rolled-up status — per Will's live-test feedback,
    /// an address difference alone must not escalate the Patient or
    /// Prescriber header to yellow/red. Address alone is never a
    /// contradiction that blocks dispensing (patients move; see
    /// src/normalize/address.ts's own stated philosophy) — it's
    /// informational at the field level only.
    ///   - Deliberately a DIFFERENT mechanism than sig's "own category"
    ///     trick: address needs to stay displayed inline under Patient /
    ///     Prescriber (it's clearly patient-identity / prescriber data,
    ///     not its own concern the way sig's fuzzy wording match is), so
    ///     instead of relocating it, OverlayViewModel filters rows
    ///     through this set before calling CategoryRollup.RollUp — see
    ///     PopulateRows.
    /// </summary>
    public static readonly IReadOnlySet<string> RollupExcludedFields = new HashSet<string>
    {
        "patientAddress",
        "prescriberAddress"
    };
}
