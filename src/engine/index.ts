/**
 * The Rx Verify matching engine.
 *
 * verify() compares a ScriptData (incoming e-prescription) against
 * EnteredData (what the technician entered in PioneerRx) and produces a
 * FieldVerdict for every field, always in FIELD_ORDER, never re-sorted.
 */

import {
  FIELD_ORDER,
  type Address,
  type DrugDescriptor,
  type FieldName,
  type FieldVerdict,
  type ScriptData,
  type EnteredData,
  type VerifyResult
} from '../types.js';
import { compareNames } from '../normalize/name.js';
import {
  compareDates,
  compareWrittenOrAvailableDate,
  compareCalculatedC2Written,
  compareAvailableForFill
} from '../normalize/date.js';
import { extractAvailableDateFromText } from '../normalize/available-date.js';
import { compareAddresses } from '../normalize/address.js';
import { compareSigs, parseSig } from '../sig/index.js';
import { compareDrugs, parseNdc, type RxNormProvider, type DrugEquivalenceEvidence } from '../drug/index.js';
import {
  compareQuantity,
  compareRefills,
  comparePrescriberName,
  comparePrescriberNpi,
  comparePrescriberPhone,
  comparePrescriberAddress
} from '../quantity/index.js';
import { compareDaw } from '../daw/index.js';

/**
 * Display formatters are DISCRIMINATED BY CALL SITE, not by duck-typing
 * the runtime shape of an unknown value. Every place below that needs to
 * turn a source/entered value into display text knows statically which
 * field it's formatting (Address, DrugDescriptor, or a plain scalar) —
 * so it calls the matching formatter directly instead of asking
 * "does this object happen to have exactly these keys?".
 *
 * This replaces an earlier version that used exact-key-set duck typing
 * (`Object.keys(v).every(k => [...].includes(k))`) to decide whether an
 * object was "address-like" or "drug-like" before falling back to
 * `JSON.stringify(v)` for anything that didn't match. That fallback is
 * exactly the raw-object-in-the-UI failure mode Will hit: any object
 * carrying so much as one extra/differently-cased key (a real risk
 * across a JSON hop from a hand-maintained C# mirror of these types —
 * see overlay/RxVerifyOverlay/Models/EngineModels.cs) would silently
 * fail the shape check and render as literal JSON in the overlay
 * instead of a human-readable line. Calling the right formatter by
 * construction removes that whole class of bug — there's no shape
 * check left to fail.
 */

function stringifyScalar(v: string | number | null | undefined): string | null {
  if (v === null || v === undefined || v === '') return null;
  return String(v);
}

/**
 * Addresses (patientAddress, prescriberAddress) display as one
 * human-readable line — "street, city, state zip" — instead of raw
 * JSON, so the source/entered columns are directly comparable at a
 * glance regardless of which side supplied split components vs a
 * single combined string (see normalize/address.ts).
 */
function stringifyAddress(v: Address | null | undefined): string | null {
  if (!v) return null;
  const street = [v.street, v.unit].filter((p) => typeof p === 'string' && p).join(' Unit ');
  const cityStateZip = [v.city, [v.state, v.zip].filter(Boolean).join(' ')]
    .filter((p) => typeof p === 'string' && p)
    .join(', ');
  return [street, cityStateZip].filter(Boolean).join(', ') || null;
}

/**
 * Drug is displayed by NAME only — never the NDC (see src/drug/index.ts:
 * real dispensed NDCs routinely differ from the e-script's stated NDC,
 * so showing it side-by-side reads as a false mismatch to a glance).
 */
function stringifyDrug(v: DrugDescriptor | null | undefined): string | null {
  if (!v) return null;
  return typeof v.name === 'string' && v.name ? v.name : null;
}

/** Display text for the SOURCE side of the daw field (source.substitutionsNotAllowed). */
function stringifySubstitutionIndicator(v: boolean | null | undefined): string | null {
  if (v === null || v === undefined) return null;
  return v ? 'Substitution NOT allowed (DAW)' : 'Substitution allowed';
}

/** Display text for the ENTERED side of the daw field (entered.daw). */
function stringifyDaw(v: boolean | null | undefined): string | null {
  if (v === null || v === undefined) return null;
  return v ? 'DAW checked' : 'DAW not checked';
}

export interface VerifyOptions {
  /**
   * Skip the drug-identity lookup (compareDrugs, which consults
   * RxNormProvider — the LocalNdcProvider backing it loads/decompresses
   * a ~130k-concept dataset, see src/drug/index.ts). Every OTHER field
   * (name/DOB/address/prescriber/sig/quantity/refills) is pure string/
   * date/number comparison and is effectively instant — there is no
   * reason those should wait on the drug lookup.
   *
   * Added per Will's live-test feedback: clicking Refresh in the
   * overlay had a noticeable lag before ANY field updated, because the
   * old single verify() call blocked on the drug lookup before
   * returning anything at all. The overlay now calls verify() twice per
   * refresh (see overlay/RxVerifyOverlay/ViewModels/OverlayViewModel.cs
   * RefreshAsync + Engine/EngineClient.cs): once with
   * skipDrugLookup=true for an immediate render of every field except
   * drug, and once (in the background, not blocking the UI) with
   * skipDrugLookup=false (or omitted) for the real drug verdict, which
   * then updates just that one row when it resolves.
   *
   * When true, the drug field's sourceValue/enteredValue are still
   * populated (stringifyDrug is cheap — no provider lookup), only the
   * comparison verdict itself is deferred — so the overlay can show the
   * actual drug names immediately with a "computing" indicator instead
   * of a blank field.
   */
  skipDrugLookup?: boolean;

  /**
   * Optional real-data equivalence evidence (RxNorm + wholesaler
   * catalog — see DrugEquivalenceEvidence in src/drug/index.ts) passed
   * straight through to compareDrugs. Absent/undefined reproduces
   * compareDrugs' pre-evidence behavior exactly (see that function's
   * own doc) — callers that don't construct RxNormDataProvider/
   * CatalogDataProvider (e.g. most tests) are completely unaffected.
   * Ignored entirely when skipDrugLookup is true, same as `provider`
   * itself, since compareDrugs isn't called at all in that case.
   */
  evidence?: DrugEquivalenceEvidence;
}

/** Reason code the drug field carries while skipDrugLookup defers the real comparison — see VerifyOptions.skipDrugLookup. Callers (the overlay) check for this exact code to know a field is still computing, not actually unverifiable. */
export const PENDING_DRUG_LOOKUP_REASON_CODE = 'pending_lookup';

/**
 * Will 2026-09-11: patient address verification off for now — remove
 * 'patientAddress' from this set to re-enable.
 *
 * Fields in this set are skipped entirely — their comparison never runs
 * and no verdict for them is emitted (same mechanism FIELD_ORDER already
 * uses for the conditional 'availableDate' verdict, see includeAvailableDate
 * below and the completeness assertion that accounts for it). The C#
 * overlay's PopulateRows (ViewModels/OverlayViewModel.cs) already tolerates
 * a missing verdict for any FieldOrder.Fields entry ("defensive: engine
 * contract guarantees all 13 fields, but never crash the UI on a contract
 * drift") and simply skips rendering that row — so omitting the verdict
 * here needs no overlay change and cannot show a yellow/red address flag.
 */
export const DISABLED_FIELDS: ReadonlySet<FieldName> = new Set<FieldName>(['patientAddress']);

/**
 * True when a catalog deaSchedule value means Schedule II. The catalog
 * stores "2" (see CatalogEntry.deaSchedule); a few tolerated spellings
 * ("II", "C2", "CII", "2N") are accepted too. Anything else is false.
 */
export function isScheduleII(deaSchedule: string | null | undefined): boolean {
  if (!deaSchedule) return false;
  return /^(?:c-?)?(?:2|ii)n?$/i.test(deaSchedule.trim());
}

/**
 * Schedule II lookup for the C2 written-date calculation. Returns true
 * ONLY when the drug positively resolves to Schedule II through the
 * wholesaler catalog already used as drug evidence (same drug match as
 * the drug verdict: the Rx's written NDC first, then free-text names);
 * false for any other schedule AND for an unmatched/ambiguous drug —
 * unknown means no calculation, never a guess.
 */
function resolveIsScheduleII(source: ScriptData, entered: EnteredData, evidence: DrugEquivalenceEvidence | undefined): boolean {
  const catalog = evidence?.catalogProvider;
  if (!catalog) return false;

  // NDC lookups first: the NDC PioneerRx has entered (the dispensed
  // product), then the Rx's written NDC. The first one found in the
  // catalog decides, so an entered NDC wins over a differing written one.
  // Only a catalog schedule of II counts as C2; no NDC hit falls through
  // to the strict name path below.
  for (const rawNdc of [entered.drug?.ndc, source.drug?.ndc]) {
    const ndc = rawNdc ? parseNdc(rawNdc) : null;
    if (!ndc) continue;
    const entry = catalog.getByNdc(ndc.normalized11);
    if (entry) return isScheduleII(entry.deaSchedule);
  }

  // Whole-ingredient-set step (combination products such as hydrocodone/
  // APAP): the Pioneer-entered name wins, then the Rx's name. A name that
  // resolves decides — C2 only when every catalog product with exactly
  // that ingredient set is Schedule II. Unknown falls through.
  if (catalog.resolveDeaScheduleByIngredientSet) {
    for (const rawName of [entered.drug?.name, source.drug?.name]) {
      if (typeof rawName !== 'string' || rawName.trim() === '') continue;
      const schedule = catalog.resolveDeaScheduleByIngredientSet(rawName);
      if (schedule !== null) return isScheduleII(schedule);
    }
  }

  if (!catalog.resolveDeaScheduleByName) return false;
  const schedules = [source.drug?.name, entered.drug?.name]
    .filter((n): n is string => typeof n === 'string' && n.trim() !== '')
    .map((n) => catalog.resolveDeaScheduleByName?.(n) ?? null)
    .filter((s): s is string => s !== null);
  // Every name that resolved must say Schedule II (any disagreement, or
  // nothing resolving at all, is "unknown").
  return schedules.length > 0 && schedules.every((s) => isScheduleII(s));
}

export function verify(
  source: ScriptData,
  entered: EnteredData,
  provider: RxNormProvider,
  options: VerifyOptions = {}
): VerifyResult {
  const enteredSigParsed = entered.sig ? parseSig(entered.sig) : null;

  const nameResult = compareNames(source.patientName, entered.patientName);
  // DOB is pastOnly: a 2-digit year that would window into the future
  // (e.g. "3/5/45" -> 2045) re-windows to the 1900s instead.
  const dobResult = compareDates(source.patientDOB, entered.patientDOB, { pastOnly: true });
  // DISABLED_FIELDS guard: skip the comparison itself, not just the
  // verdict, when patient address checking is off — see DISABLED_FIELDS.
  const addressResult = DISABLED_FIELDS.has('patientAddress')
    ? null
    : compareAddresses(source.patientAddress, entered.patientAddress);
  const prescriberNameResult = comparePrescriberName(source.prescriber?.name, entered.prescriber?.name);
  const prescriberNpiResult = comparePrescriberNpi(source.prescriber?.npi, entered.prescriber?.npi);
  const prescriberPhoneResult = comparePrescriberPhone(source.prescriber?.phone, entered.prescriber?.phone);
  const prescriberAddressResult = comparePrescriberAddress(source.prescriber?.address, entered.prescriber?.address);
  // Round 5, fix 3: folds source.availableDate awareness into the
  // dateWritten verdict — see compareWrittenOrAvailableDate's doc
  // (normalize/date.ts). Behaves exactly like plain compareDates when
  // source.availableDate is absent.
  //
  // C2 feature (Will, HQ MSG#2055): PioneerRx hides the Written date of
  // a Schedule II Rx once an available-for-fill date is entered, but
  // still shows Expire — written = Expire - 90 days. Applied ONLY when
  // PioneerRx's written date is blank AND Expire is present AND the drug
  // positively resolves to Schedule II; never when PioneerRx shows a
  // written date, and never for other schedules or an unmatched drug.
  // Blank means the control was FOUND and is empty (""): an absent/null written date is a control that was
  // not found or could not be read, which never triggers the calculation.
  const enteredWrittenBlank = typeof entered.dateWritten === 'string' && entered.dateWritten.trim() === '';
  const enteredExpirePresent = !!entered.expirationDate && entered.expirationDate.trim() !== '';
  const isC2 = resolveIsScheduleII(source, entered, options.evidence);
  const useC2Calculation = enteredWrittenBlank && enteredExpirePresent && isC2;
  const dateWrittenResult = useC2Calculation
    ? compareCalculatedC2Written(source.dateWritten, entered.expirationDate)
    : compareWrittenOrAvailableDate(source.dateWritten, source.availableDate, entered.dateWritten);

  // Rx-side available-for-fill date: the "Available:" label (source.
  // availableDate), else a date found in the notes, else in the
  // instructions (sig) — see normalize/available-date.ts. Only the
  // label value ever feeds the written-date logic above (unchanged for
  // non-C2); notes/sig only feed the availableDate row below.
  const sourceAvailableEffective =
    stringifyScalar(source.availableDate) ??
    extractAvailableDateFromText(source.notes) ??
    extractAvailableDateFromText(source.sig) ??
    null;
  // "Control not found" vs "control found but empty": the overlay sends
  // entered.availableDate as null/absent when PioneerRx's available-for-
  // fill control was NOT found on screen (its AutomationId is still
  // unconfirmed), and as "" when the control was found and is empty.
  // Only a found control may be compared; a control that wasn't read
  // never produces a yellow "none entered in PioneerRx".
  const enteredAvailableControlRead = entered.availableDate !== undefined && entered.availableDate !== null;
  const enteredAvailable = stringifyScalar(entered.availableDate);
  // Legacy behavior (round 5 fix 3) is kept exactly for a non-C2 Rx
  // whose label-based Available date is the ONLY available-date signal
  // (no value entered in PioneerRx, control found-empty OR not read):
  // the row mirrors the written verdict. A C2 Rx whose control was not
  // read gets NO Available row. Everything else gets the real
  // Rx-available vs PioneerRx-available comparison.
  const legacyAvailableMirror = stringifyScalar(source.availableDate) !== null && !isC2 && enteredAvailable === null;
  const availableDateResult = legacyAvailableMirror
    ? dateWrittenResult
    : compareAvailableForFill(sourceAvailableEffective, enteredAvailable);
  const drugResult = options.skipDrugLookup
    ? {
        status: 'yellow' as const,
        reasonCode: PENDING_DRUG_LOOKUP_REASON_CODE,
        explanation: 'Drug identity lookup is still running against the local NDC dataset — this field will update in place.'
      }
    : compareDrugs(source.drug, entered.drug, provider, options.evidence);
  const sigResult = compareSigs(source.sig, entered.sig);
  const quantityResult = compareQuantity(
    source.quantity,
    source.quantityUnit,
    entered.quantity,
    entered.quantityUnit,
    enteredSigParsed
  );
  const refillsResult = compareRefills(source.refills, entered.refills, source.refillsFromTotalFills);
  const dawResult = compareDaw(source.substitutionsNotAllowed, entered.daw);

  // Round 5, fix 3: whether the conditional 'availableDate' verdict row
  // is rendered — computed once and reused both at construction (below)
  // and in the completeness assertion (further down), so the two can
  // never drift apart.
  const includeAvailableDate =
    legacyAvailableMirror ||
    (enteredAvailableControlRead && (sourceAvailableEffective !== null || enteredAvailable !== null));

  const verdicts: FieldVerdict[] = [
    {
      field: 'patientName',
      ...nameResult,
      sourceValue: stringifyScalar(source.patientName),
      enteredValue: stringifyScalar(entered.patientName)
    },
    {
      field: 'patientDOB',
      ...dobResult,
      sourceValue: stringifyScalar(source.patientDOB),
      enteredValue: stringifyScalar(entered.patientDOB)
    },
    // DISABLED_FIELDS: omitted entirely (never rendered/flagged) when
    // 'patientAddress' is in the set, same mechanism as the conditional
    // 'availableDate' verdict below.
    ...(addressResult
      ? [
          {
            field: 'patientAddress' as const,
            ...addressResult,
            sourceValue: stringifyAddress(source.patientAddress),
            enteredValue: stringifyAddress(entered.patientAddress)
          }
        ]
      : []),
    {
      field: 'prescriberName',
      ...prescriberNameResult,
      sourceValue: stringifyScalar(source.prescriber?.name),
      enteredValue: stringifyScalar(entered.prescriber?.name)
    },
    {
      field: 'prescriberNpi',
      ...prescriberNpiResult,
      sourceValue: stringifyScalar(source.prescriber?.npi),
      enteredValue: stringifyScalar(entered.prescriber?.npi)
    },
    {
      field: 'prescriberPhone',
      ...prescriberPhoneResult,
      sourceValue: stringifyScalar(source.prescriber?.phone),
      enteredValue: stringifyScalar(entered.prescriber?.phone)
    },
    {
      field: 'prescriberAddress',
      ...prescriberAddressResult,
      sourceValue: stringifyAddress(source.prescriber?.address),
      enteredValue: stringifyAddress(entered.prescriber?.address)
    },
    {
      field: 'dateWritten',
      ...dateWrittenResult,
      sourceValue: stringifyScalar(source.dateWritten),
      enteredValue: stringifyScalar(entered.dateWritten)
    },
    // Round 5, fix 3: conditional — only rendered when the source
    // actually shows an Available date (see FIELD_ORDER's doc, types.ts).
    // Purely informational: mirrors dateWrittenResult (the SAME
    // comparison already folds Available-awareness in, above) so the
    // overlay can show which source date the Written verdict was
    // actually checked against.
    ...(includeAvailableDate
      ? [
          {
            field: 'availableDate' as const,
            ...availableDateResult,
            sourceValue: sourceAvailableEffective,
            enteredValue: legacyAvailableMirror ? stringifyScalar(entered.dateWritten) : enteredAvailable
          }
        ]
      : []),
    {
      field: 'quantity',
      ...quantityResult,
      sourceValue: stringifyScalar(source.quantity),
      enteredValue: stringifyScalar(entered.quantity)
    },
    {
      field: 'refills',
      ...refillsResult,
      sourceValue: stringifyScalar(source.refills),
      enteredValue: stringifyScalar(entered.refills)
    },
    {
      field: 'daw',
      ...dawResult,
      sourceValue: stringifySubstitutionIndicator(source.substitutionsNotAllowed),
      enteredValue: stringifyDaw(entered.daw)
    },
    {
      field: 'drug',
      ...drugResult,
      sourceValue: stringifyDrug(source.drug),
      enteredValue: stringifyDrug(entered.drug)
    },
    {
      field: 'sig',
      ...sigResult,
      sourceValue: stringifyScalar(source.sig),
      enteredValue: stringifyScalar(entered.sig)
    }
  ];

  // Sanity check: verdicts must appear in FIELD_ORDER's relative order.
  // This is a hard product requirement, so we assert it rather than
  // silently trusting the literal array above. A strict index-for-index
  // match no longer works as of round 5 fix 3 — 'availableDate' is
  // CONDITIONAL (only present when source.availableDate is set, see
  // FIELD_ORDER's doc in types.ts) and every other field is always
  // present, so instead this walks FIELD_ORDER once, advancing past any
  // field verdicts skips, and fails only if a verdict's field is missing
  // from FIELD_ORDER entirely or shows up OUT of relative order.
  let fieldOrderCursor = 0;
  verdicts.forEach((v) => {
    while (fieldOrderCursor < FIELD_ORDER.length && FIELD_ORDER[fieldOrderCursor] !== v.field) {
      fieldOrderCursor++;
    }
    if (fieldOrderCursor >= FIELD_ORDER.length) {
      throw new Error(`Engine output order violation: ${v.field} is missing from FIELD_ORDER or appears out of order.`);
    }
    fieldOrderCursor++;
  });

  // NON-BLOCKING HARDENING (reviewer, round 5 fix 3 follow-up): the
  // subsequence check above only catches a field appearing OUT of
  // relative order or missing from FIELD_ORDER entirely — it does NOT
  // catch a mandatory field silently dropped from the verdicts array
  // (e.g. a future edit that accidentally deletes the 'quantity' entry
  // above), since a shorter subsequence is still a valid subsequence.
  // Restores that fail-fast guarantee explicitly: the verdict count must
  // equal FIELD_ORDER's length, minus exactly the conditional fields
  // that are legitimately absent (today: just 'availableDate', via the
  // same includeAvailableDate flag construction used above — never
  // computed independently, so this can't silently drift out of sync
  // with which fields are actually conditional).
  const expectedVerdictCount =
    FIELD_ORDER.length - (includeAvailableDate ? 0 : 1) - DISABLED_FIELDS.size;
  if (verdicts.length !== expectedVerdictCount) {
    throw new Error(
      `Engine output completeness violation: expected ${expectedVerdictCount} verdicts (FIELD_ORDER has ${FIELD_ORDER.length}, availableDate ${includeAvailableDate ? 'included' : 'excluded'}, ${DISABLED_FIELDS.size} field(s) disabled), got ${verdicts.length}.`
    );
  }

  const summary = {
    green: verdicts.filter((v) => v.status === 'green').length,
    yellow: verdicts.filter((v) => v.status === 'yellow').length,
    red: verdicts.filter((v) => v.status === 'red').length,
    total: verdicts.length
  };

  return { verdicts, summary };
}
