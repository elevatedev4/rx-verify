using System.Collections.Generic;

namespace RxVerifyOverlay.Uia;

/// <summary>
/// AutomationIds (ENTERED / left RxDetailsPanel) and Escript-tree
/// container/key names (SOURCE / ux10Dot6Escript), replacing the old
/// label-text + fractional-position heuristics entirely — those were
/// inferred from screenshots and never validated; this version is
/// confirmed against two REAL UIA dumps Will captured off a live
/// PioneerRx "Edit Rx" workstation (one with the Escript tab active, one
/// with the Image tab active — both showed the identical RxDetailsPanel
/// AutomationId shape, which is the whole point: the left entered panel
/// is stable regardless of which right-hand tab is open). The raw dumps
/// themselves are NOT checked into this repo (they contain a real
/// patient's PHI) — see the manager session's scratchpad for them if you
/// need to re-verify something here.
/// </summary>
public static class FieldMap
{
    /// <summary>
    /// PioneerRx window titles always start with the screen name
    /// ("Edit Rx - &lt;rx number&gt; - ...", confirmed in both real dumps).
    /// </summary>
    public static readonly string[] TargetWindowTitlePrefixes =
    {
        "Pre-Check Rx",
        "Edit Rx",
        "New Rx"
    };

    /// <summary>
    /// Executable process name(s) PioneerRx runs under — used by
    /// IntegratedOverlayCoordinator's foreground/presence checks (not by
    /// TryAttach, which matches by window title instead). Owner confirmed
    /// via Task Manager on 2026-08-11 that the real executable is
    /// PioneerPharmacy.exe, not PioneerRx.exe as originally assumed — kept
    /// "PioneerRx" as a second entry in case a different install/version
    /// runs under that name instead.
    /// </summary>
    public static readonly string[] TargetProcessNames = { "PioneerPharmacy", "PioneerRx" };

    // ------------------------------------------------------------------
    // ENTERED (LEFT RxDetailsPanel) — found by AutomationId ANYWHERE
    // under the window (never a fixed ancestor chain, since the
    // right-hand tab's content is lazily rendered and must not affect
    // whether these are found).
    // ------------------------------------------------------------------

    /// <summary>Text, read-only. .Name IS the value directly, e.g. "1/1/1990" — confirmed identical in both real dumps.</summary>
    public const string EnteredPatientDobId = "uxPatientDOB";

    /// <summary>Text, read-only. .Name IS the value, one free-text line (no separate city/state/zip controls), e.g. "100 Fake St Testville, KS".</summary>
    public const string EnteredPatientAddressId = "uxPatientAddress";

    /// <summary>
    /// Edit. In BOTH real dumps, .Name is the placeholder "Patient:" —
    /// neither dump captured this control with a real patient name
    /// visibly populated via .Name. The actual typed/selected value must
    /// come from ValuePattern; see
    /// UiaTreeWalker.ReadEditOrComboByAutomationId for the documented
    /// ValuePattern-then-Name fallback, and confirm on a live workstation
    /// that ValuePattern actually returns the real name here.
    /// </summary>
    public const string EnteredPatientQuickSearchId = "uxPatientQuickSearch";

    /// <summary>Edit. Same ValuePattern caveat as EnteredPatientQuickSearchId — .Name in both dumps is the placeholder "Written By:".</summary>
    public const string EnteredPrescriberQuickSearchId = "uxPrescriberQuickSearch";

    /// <summary>Text, read-only. .Name IS the NPI digits directly, e.g. "1234567890" — confirmed identical in both real dumps.</summary>
    public const string EnteredPrescriberNpiId = "uxNpi";

    /// <summary>
    /// Text, read-only. .Name IS the phone number directly, e.g.
    /// "(555) 123-4567" — confirmed in both real dumps (next to
    /// lblPhone, inside uxPrescriberPanel). Added per Will's live-test
    /// feedback so prescriber phone can be its own compared field
    /// alongside name/NPI/address.
    /// </summary>
    public const string EnteredPrescriberPhoneId = "uxPrescriberPhone";

    /// <summary>
    /// Text, read-only. .Name IS the address directly, ONE combined
    /// line (no separate city/state/zip controls), e.g. "1 Clinic Way
    /// Ste A Sampletown, KS 12345" — confirmed in both real dumps. Added
    /// per Will's live-test feedback (see EnteredPrescriberPhoneId).
    /// </summary>
    public const string EnteredPrescriberAddressId = "uxWrittenByAddress";

    /// <summary>Edit. Label placeholder "Item:" in both dumps; real drug name must come via ValuePattern.</summary>
    public const string EnteredItemQuickSearchId = "uxPrescribedItemQuickSearch";

    /// <summary>Edit. Label placeholder "Quantity:" in both dumps.</summary>
    public const string EnteredQuantityId = "uxQuantityPrescribed";

    /// <summary>ComboBox (e.g. unit "ML"/"EA"). Its inner Edit child (AutomationId "1001") had an empty Name in both dumps — read ValuePattern on the ComboBox element itself first.</summary>
    public const string EnteredQuantityUnitId = "uxQuantityPrescribedUnit";

    /// <summary>Edit. Label placeholder "Refills:" in both dumps.</summary>
    public const string EnteredRefillsId = "uxRefills";

    /// <summary>
    /// CheckBox, name "DAW" — confirmed against escript-249.txt's paired
    /// entered-panel dump (uia-dump.txt shows the same control): "CheckBox
    /// name='DAW' id='uxDawCode'". Read via IsToggled (ToggleState), not
    /// ValuePattern/Name (see UiaTreeWalker.ReadCheckBoxByAutomationId) —
    /// a CheckBox's .Name is its static label ("DAW"), not its checked
    /// state.
    /// </summary>
    public const string EnteredDawId = "uxDawCode";

    /// <summary>
    /// Edit. UNLIKE every other Edit field above, .Name on THIS control
    /// is confirmed (in both real dumps) to already BE the actual typed
    /// sig text — not a placeholder — e.g. "APPLY A SMALL AMOUNT TO THE
    /// AFFECTED AREA TWICE DAILY AS NEEDED." So even without ValuePattern
    /// support the Name-fallback in ReadEditOrComboByAutomationId is
    /// already correct for this one control specifically.
    /// </summary>
    public const string EnteredDirectionsId = "uxDirections";

    /// <summary>Edit. Label placeholder "Written:" in both dumps.</summary>
    public const string EnteredWrittenDateId = "uxWrittenDate";

    /// <summary>Edit. Label placeholder "Expire:" in both dumps. Read into PrescriptionRecord.ExpirationDate (C2 feature, Will HQ MSG#2055): the engine calculates a Schedule II written date as Expire - 90 days when PioneerRx's written date is blank.</summary>
    public const string EnteredExpirationDateId = "uxExpirationDate";

    /// <summary>
    /// PioneerRx's available-for-fill date. NEEDS A LIVE CHECK: this
    /// AutomationId is a BEST GUESS (following uxWrittenDate /
    /// uxExpirationDate naming) — it appears in none of the repo's UIA
    /// dumps, fixtures or docs. Confirm on a live PioneerRx workstation
    /// ("Dump UIA Tree" on an Rx with an available-for-fill date entered)
    /// and correct this constant if it differs. While wrong, when the control
    /// is not found, FieldReader sends AvailableDate = null ("not read") and
    /// the engine makes NO Available comparison (a found-but-empty control
    /// sends "" and DOES compare). Diagnose lists this id and whether it was found.
    /// </summary>
    public const string EnteredAvailableDateId = "uxAvailableDate";

    // ------------------------------------------------------------------
    // SOURCE (Escript tab UIA Tree, AutomationId ux10Dot6Escript) —
    // container/key names confirmed against escript-249.txt's full real
    // tree (an NCPDP SCRIPT NewRx message).
    // ------------------------------------------------------------------

    /// <summary>The Tree control itself. Search for it by AutomationId anywhere under the window — do NOT hardcode the ancestor chain (cntEscript/uxEscriptViewer/uxTabControl/EscriptEPCS/...), the Escript tab renders lazily and may not exist at all if that tab has never been opened.</summary>
    public const string EscriptTreeAutomationId = "ux10Dot6Escript";

    /// <summary>
    /// The center content tab strip — the Dispense [1] / Image [2] /
    /// Escript [3] / DUR-More [4] / ... TabItems live as direct children
    /// of this Tab control, alongside whichever single Pane (cntEscript,
    /// cntImageTab, ...) is currently selected/rendered. Confirmed in both
    /// real dumps (same AutomationId, same nesting, under
    /// RxDetailsPanel's sibling cntCommonTab/uxRxCommonControl). Used by
    /// UiaTreeWalker.SelectCenterTabByPrefix/RestoreCenterTabByName to
    /// programmatically flip to Escript, read its tree, and flip back —
    /// see FieldReader.ReadSource. NOTE: the bracketed index on each
    /// TabItem's Name shifts depending on which tabs exist for a given Rx
    /// (the Image-tab-active dump has NO Escript tab at all, and its
    /// later tabs are numbered one lower than in the Escript-tab-active
    /// dump) — always match by Name prefix ("Escript"), never the full
    /// bracketed name.
    /// </summary>
    public const string CenterTabControlAutomationId = "cntTabControl";

    /// <summary>Prefix (not exact match — see CenterTabControlAutomationId doc) for the Escript TabItem's Name.</summary>
    public const string EscriptTabNamePrefix = "Escript";

    // ------------------------------------------------------------------
    // OUTER TAB STRIP (Common / Patient Education / Interactions / Fill
    // History / ...) — a DIFFERENT, OUTER Tab control than
    // CenterTabControlAutomationId's Dispense/Image/Escript/DUR-More
    // strip (which lives INSIDE Common). No confirmed AutomationId exists
    // for the outer Tab control itself, but two of its children ARE
    // dump-confirmed (same nesting in both real dumps, under
    // RxDetailsPanel's sibling cntCommonTab/uxRxCommonControl) — used by
    // Uia/CommonTabGate.cs to detect whether Common is the active outer
    // tab right now (owner report: verdict boxes must hide when the
    // pharmacist switches off Common, reappear when they switch back).
    // ------------------------------------------------------------------

    /// <summary>
    /// Prefix (not exact match — see EscriptTabNamePrefix's bracketed-
    /// index caveat above) for the OUTER Common TabItem's Name.
    /// PRIMARY signal in Uia/CommonTabGate.cs: found anywhere under the
    /// window (no fixed ancestor path — the outer Tab control itself has
    /// no confirmed AutomationId to search by), its SelectionItemPattern.
    /// IsSelected says definitively whether Common is the active outer
    /// tab. Read-only — CommonTabGate must never call Select() on this.
    /// </summary>
    public const string OuterCommonTabNamePrefix = "Common";

    /// <summary>
    /// The Common tab's own content pane. Confirmed in both real dumps
    /// (same AutomationId, same nesting, under RxDetailsPanel's sibling
    /// cntCommonTab/uxRxCommonControl). SECONDARY signal in
    /// Uia/CommonTabGate.cs, used only when the outer Common TabItem
    /// (OuterCommonTabNamePrefix) can't be located at all — search for it
    /// anywhere under the window, do NOT hardcode the ancestor chain
    /// (same guidance as EscriptTreeAutomationId above).
    /// </summary>
    public const string OuterCommonPaneAutomationId = "cntCommonTab";

    /// <summary>
    /// Sibling of OuterCommonPaneAutomationId, also confirmed in both
    /// real dumps under the same nesting. Not currently searched for
    /// directly by CommonTabGate (cntCommonTab alone is sufficient as the
    /// pane-presence signal) — kept here as a documented, dump-confirmed
    /// AutomationId in case a future gate needs a second corroborating
    /// signal.
    /// </summary>
    public const string OuterCommonControlAutomationId = "uxRxCommonControl";

    public const string NodeBody = "Body";
    public const string NodeNewRx = "NewRx";
    public const string NodePatient = "Patient";
    public const string NodeName = "Name";
    public const string NodeDateOfBirth = "DateOfBirth";
    public const string NodeAddress = "Address";
    public const string NodePrescriber = "Prescriber";
    public const string NodeIdentification = "Identification";
    public const string NodeMedicationPrescribed = "MedicationPrescribed";
    public const string NodeDrugCoded = "DrugCoded";
    public const string NodeProductCode = "ProductCode";
    public const string NodeQuantity = "Quantity";
    public const string NodeWrittenDate = "WrittenDate";
    public const string NodeSig = "Sig";

    /// <summary>
    /// Direct leaf on MedicationPrescribed, format "Substitutions: &lt;code&gt;
    /// (&lt;description&gt;)" — confirmed against escript-249.txt, e.g.
    /// "Substitutions: 0 (No Product Selection Indicated)". No embedded
    /// ": " inside the parenthetical description, so the general
    /// first-": "-split (Leaf()) parses this correctly without a
    /// Refills-style special case. NCPDP SCRIPT code 1 ("Substitution Not
    /// Allowed by Prescriber") is the only code that means DAW is
    /// required; every other code observed/documented permits
    /// substitution. See EscriptTreeParser.ParseSubstitutionsNotAllowed.
    /// </summary>
    public const string KeySubstitutions = "Substitutions";

    /// <summary>
    /// Container name for prescriber/message free-text notes (NCPDP
    /// SCRIPT "Note" element). UNCONFIRMED against a real dump — neither
    /// escript-249.txt nor any other captured dump contains a NewRx
    /// message WITH a Note present (the sample script has none), so this
    /// name/shape is inferred from the NCPDP SCRIPT schema convention,
    /// not verified against Will's live UIA tree. Flag: a fresh "Dump UIA
    /// Tree" capture on an e-script that actually carries a note is
    /// needed to confirm the exact node name/nesting before trusting this
    /// in production — see EscriptTreeParser.ParseNotes for the
    /// defensive, best-effort search this drives.
    /// </summary>
    public const string NodeNote = "Note";

    /// <summary>Leaf key for note free text, if Note is a container rather than a direct "Note: &lt;text&gt;" leaf. Same UNCONFIRMED caveat as NodeNote.</summary>
    public const string KeyNoteText = "NoteText";

    /// <summary>
    /// Container under Prescriber (and Patient/Pharmacy) holding
    /// PrimaryTelephone/Fax sub-containers — confirmed against
    /// escript-249.txt: Prescriber &gt; CommunicationNumbers &gt;
    /// PrimaryTelephone &gt; "Number: &lt;digits&gt;". Used for the
    /// prescriber phone field added per Will's live-test feedback.
    /// </summary>
    public const string NodeCommunicationNumbers = "CommunicationNumbers";
    public const string NodePrimaryTelephone = "PrimaryTelephone";

    public const string KeyLastName = "LastName";
    public const string KeyFirstName = "FirstName";
    public const string KeyMiddleName = "MiddleName";
    public const string KeyDate = "Date";
    public const string KeyAddressLine1 = "AddressLine1";
    public const string KeyCity = "City";
    public const string KeyStateProvince = "StateProvince";
    public const string KeyPostalCode = "PostalCode";
    public const string KeyNpi = "NPI";
    public const string KeyDrugDescription = "DrugDescription";
    public const string KeyCode = "Code";
    public const string KeyValue = "Value";
    public const string KeyQuantityUnitOfMeasure = "QuantityUnitOfMeasure";
    public const string KeyNumber = "Number";
    public const string KeySigText = "SigText";
    // KeyDaysSupply removed: days supply is no longer read, compared, or
    // displayed anywhere in the engine or overlay (per Will's live-test
    // feedback — it wasn't a meaningful discrepancy signal for this
    // workflow).

    /// <summary>
    /// The Refills leaf's raw text embeds its own colon inside a
    /// parenthetical, e.g. "Refills (NewRx: One dispense, plus
    /// (Quantity) refills): 1" — a naive split-on-FIRST-": " breaks on
    /// the "NewRx: One dispense" colon. EscriptTreeParser special-cases
    /// any leaf whose Name starts with this prefix and splits on the
    /// LAST ": " instead, which lands correctly right after the closing
    /// paren and before the integer refill count. See
    /// EscriptTreeParser.ParseRefills / SplitKeyValue.
    /// </summary>
    public const string RefillsKeyPrefix = "Refills (";

    /// <summary>
    /// Leaf-key prefixes for a renewal-response-style refill count, e.g.
    /// "Total fills: 4" or the same verbose parenthetical/multi-colon
    /// style as RefillsKeyPrefix above ("Total fills (...): 4") — seen on
    /// RESPONDED renewal/refill-request e-scripts, where PioneerRx/the
    /// vendor reports the total number of fills (initial fill PLUS
    /// refills) rather than a plain refill count. TWO prefixes (not a
    /// bare "Total fills"), each requiring the immediate delimiter right
    /// after the two words — a naive StartsWith("Total fills") would
    /// over-match any unrelated label that happens to start with those
    /// same two words (e.g. a hypothetical "Total fills authorized this
    /// year: 12"); requiring ": " or " (" immediately after keeps this as
    /// tight as RefillsKeyPrefix's own "Refills (" delimiter. Matched
    /// case-insensitively (real vendor casing hasn't been confirmed
    /// against a live renewal-response dump). EscriptTreeParser.ParseRefills
    /// sets PrescriptionRecord.RefillsFromTotalFills=true when the value
    /// came from one of these keys instead of RefillsKeyPrefix — the raw
    /// value itself passes through UNTRANSFORMED; the engine
    /// (rx-verify src/quantity/index.ts compareRefills) is the single
    /// source of truth for subtracting 1. When BOTH a RefillsKeyPrefix
    /// leaf and one of these are present on the same MedicationPrescribed
    /// node, RefillsKeyPrefix wins — see ParseRefills.
    /// </summary>
    public static readonly string[] TotalFillsKeyPrefixes = { "Total fills: ", "Total fills (" };

    // ------------------------------------------------------------------
    // INTEGRATED MODE (Integrated/IntegratedOverlayCoordinator.cs) — maps
    // every Models.FieldOrder.Fields key to the SAME entered-side
    // AutomationId FieldReader.ReadEntered() already reads that field's
    // VALUE from, so FieldReader.ReadEnteredFieldRects() can capture each
    // field's on-screen BoundingRectangle (for drawing a verdict box over
    // it) using the exact same element lookup/cache as the value read —
    // never a second, independently-drifting mapping. Every FieldOrder
    // field has a 1:1 entered-side control, so this dictionary is
    // complete (see RxVerifyOverlay.Tests/FieldMapEnteredRectMappingTests.cs,
    // which asserts that against FieldOrder.Fields directly).
    // ------------------------------------------------------------------
    public static readonly IReadOnlyDictionary<string, string> EnteredAutomationIdByField = new Dictionary<string, string>
    {
        ["patientName"] = EnteredPatientQuickSearchId,
        ["patientDOB"] = EnteredPatientDobId,
        ["patientAddress"] = EnteredPatientAddressId,
        ["prescriberName"] = EnteredPrescriberQuickSearchId,
        ["prescriberNpi"] = EnteredPrescriberNpiId,
        ["prescriberPhone"] = EnteredPrescriberPhoneId,
        ["prescriberAddress"] = EnteredPrescriberAddressId,
        ["dateWritten"] = EnteredWrittenDateId,
        ["availableDate"] = EnteredAvailableDateId,
        ["quantity"] = EnteredQuantityId,
        ["refills"] = EnteredRefillsId,
        ["daw"] = EnteredDawId,
        ["drug"] = EnteredItemQuickSearchId,
        ["sig"] = EnteredDirectionsId
    };
}
