import { describe, it, expect } from 'vitest';
import {
  calculateC2WrittenFromExpire,
  compareCalculatedC2Written,
  compareAvailableForFill,
  parseDate
} from '../src/normalize/date.js';
import { extractAvailableDateFromText } from '../src/normalize/available-date.js';
import { verify, isScheduleII, type VerifyOptions } from '../src/engine/index.js';
import { FixtureProvider, type DrugEquivalenceEvidence } from '../src/drug/index.js';
import { parseEscriptOcr, type OcrWord } from '../src/ocr/parseEscriptOcr.js';
import { CatalogDataProvider, catalogNameIndexKeys, resolveDeaScheduleByName, resolveDeaScheduleByIngredientSet } from '../src/drug/catalog.js';

/**
 * SYNTHETIC DATA ONLY. Drug names/NDCs below are invented; no real
 * patient, prescriber or prescription data appears anywhere.
 */

const provider = new FixtureProvider();

/** Fake wholesaler catalog: one invented C2, one invented non-controlled drug. */
const SCHEDULES_BY_NDC: Record<string, string> = {
  '99999000101': '2', // invented C2
  '99999000202': '0', // invented non-controlled
  '99999000303': '4' // invented C4
};
const SCHEDULES_BY_NAME: Record<string, string> = {
  'zylodrine 10mg tablet': '2',
  'quillamine 5mg tablet': '0'
};
const fakeCatalog: NonNullable<DrugEquivalenceEvidence['catalogProvider']> = {
  getByNdc: (ndc11) => (ndc11 in SCHEDULES_BY_NDC ? { gcn: null, deaSchedule: SCHEDULES_BY_NDC[ndc11] ?? null } : null),
  resolveGcnByName: () => null,
  resolveDeaScheduleByName: (name) => SCHEDULES_BY_NAME[name.trim().toLowerCase()] ?? null
};
const withCatalog: VerifyOptions = { evidence: { catalogProvider: fakeCatalog } };

const C2_DRUG = { name: 'Zylodrine 10mg Tablet', ndc: '99999-0001-01' };

function verdictOf(result: ReturnType<typeof verify>, field: string) {
  const v = result.verdicts.find((x) => x.field === field);
  if (!v) throw new Error(`no verdict for ${field}`);
  return v;
}

describe('calculateC2WrittenFromExpire: Expire 2-digit years are always 2000-2099', () => {
  it('maps 2-digit years above the usual 49 pivot into the 2000s, not the 1900s', () => {
    expect(calculateC2WrittenFromExpire('2/2/70')).toBe('2069-11-04');
    expect(calculateC2WrittenFromExpire('2/2/99')).toBe('2098-11-04');
    expect(calculateC2WrittenFromExpire('2/2/27')).toBe('2026-11-04');
    expect(calculateC2WrittenFromExpire('2/2/00')).toBe('1999-11-04'); // Expire 2000-02-02 minus 90 days
  });

  it('a four-digit Expire year is unchanged', () => {
    expect(calculateC2WrittenFromExpire('2/2/2027')).toBe('2026-11-04');
  });
});

describe('calculateC2WrittenFromExpire (written = Expire - 90 days)', () => {
  it("Will's example: Expire 2/2/27 -> written 11/4/26", () => {
    expect(calculateC2WrittenFromExpire('2/2/27')).toBe('2026-11-04');
  });

  it('is exactly 90 days, NOT calendar 3 months (11/4/26 + 3 months would be 2/4/27)', () => {
    expect(calculateC2WrittenFromExpire('2/4/27')).toBe('2026-11-06');
  });

  it('crosses a year boundary', () => {
    expect(calculateC2WrittenFromExpire('1/15/2027')).toBe('2026-10-17');
  });

  it('crosses a month boundary (31-day and 30-day months)', () => {
    expect(calculateC2WrittenFromExpire('3/31/2026')).toBe('2025-12-31');
    expect(calculateC2WrittenFromExpire('6/30/2026')).toBe('2026-04-01');
  });

  it('handles a leap year (Feb 29 inside the window)', () => {
    // 2028 is a leap year: 90 days before 3/1/2028 is 12/2/2027.
    expect(calculateC2WrittenFromExpire('3/1/2028')).toBe('2027-12-02');
    // Non-leap: 90 days before 3/1/2027 is 12/1/2026.
    expect(calculateC2WrittenFromExpire('3/1/2027')).toBe('2026-12-01');
    // Expire ON a leap day.
    expect(calculateC2WrittenFromExpire('2/29/2028')).toBe('2027-12-01');
  });

  it('accepts ISO and month-name Expire formats', () => {
    expect(calculateC2WrittenFromExpire('2027-02-02')).toBe('2026-11-04');
    expect(calculateC2WrittenFromExpire('Feb 2, 2027')).toBe('2026-11-04');
  });

  it('returns null for blank or unparseable Expire', () => {
    expect(calculateC2WrittenFromExpire('')).toBeNull();
    expect(calculateC2WrittenFromExpire(undefined)).toBeNull();
    expect(calculateC2WrittenFromExpire('soon')).toBeNull();
  });
});

describe('compareCalculatedC2Written', () => {
  it('GREEN, explaining the date was calculated from Expire, when it matches the Rx written date', () => {
    const r = compareCalculatedC2Written('11/4/26', '2/2/27');
    expect(r.status).toBe('green');
    expect(r.reasonCode).toBe('c2_written_from_expire_match');
    expect(r.explanation).toContain('calculated from Expire');
  });

  it('RED showing both the calculated date and the Rx date on a mismatch', () => {
    const r = compareCalculatedC2Written('11/5/26', '2/2/27');
    expect(r.status).toBe('red');
    expect(r.explanation).toContain('11/4/2026');
    expect(r.explanation).toContain('11/5/2026');
  });

  it('YELLOW when the Rx has no written date or either date is unparseable', () => {
    expect(compareCalculatedC2Written('', '2/2/27').status).toBe('yellow');
    expect(compareCalculatedC2Written('11/4/26', 'garbage').status).toBe('yellow');
    expect(compareCalculatedC2Written('garbage', '2/2/27').status).toBe('yellow');
  });
});

describe('compareAvailableForFill', () => {
  it('GREEN on match across formats, RED on mismatch', () => {
    expect(compareAvailableForFill('11/30/26', 'Nov 30, 2026').status).toBe('green');
    expect(compareAvailableForFill('11/30/26', '12/1/26').status).toBe('red');
  });

  it('YELLOW with a clear explanation when only one side has a date', () => {
    const noPioneer = compareAvailableForFill('11/30/26', undefined);
    expect(noPioneer.status).toBe('yellow');
    expect(noPioneer.explanation).toMatch(/none is entered in PioneerRx/);
    const noRx = compareAvailableForFill(undefined, '11/30/26');
    expect(noRx.status).toBe('yellow');
    expect(noRx.explanation).toMatch(/none was found on the Rx/);
  });
});

describe('extractAvailableDateFromText', () => {
  const phrases: Array<[string, string]> = [
    ['Available: 11/30/26', '11/30/26'],
    ['available 11/30/26', '11/30/26'],
    ['AVAILABLE ON 11/30/2026', '11/30/2026'],
    ['Avail date: 11/30/26', '11/30/26'],
    ['DNF 11/30/26', '11/30/26'],
    ['DNF until 11/30/26', '11/30/26'],
    ['dnf before 11/30/26', '11/30/26'],
    ['DNF: 11/30/26', '11/30/26'],
    ['D.N.F. until 11/30/26', '11/30/26'],
    ['Do not fill until 11/30/26', '11/30/26'],
    ['DO NOT FILL BEFORE 11/30/26', '11/30/26'],
    ['Do not fill prior to 11/30/26', '11/30/26'],
    ['Not to be filled before 11/30/26', '11/30/26'],
    ['not to be filled until 11/30/26', '11/30/26'],
    ['NTB 11/30/26', '11/30/26'],
    ['Fill on or after 11/30/26', '11/30/26'],
    ['fill after 11/30/26', '11/30/26'],
    ['Earliest fill date 11/30/26', '11/30/26'],
    ['Earliest fill: 11/30/26', '11/30/26'],
    ['DNF until 11-30-26', '11/30/26'],
    ['DNF until 11.30.2026', '11/30/2026'],
    ['DNF until 2026-11-30', '2026-11-30'],
    ['DNF until Nov 30, 2026', 'Nov 30, 2026']
  ];

  for (const [text, expected] of phrases) {
    it(`finds the date in "${text}"`, () => {
      expect(extractAvailableDateFromText(text)).toBe(expected);
      expect(parseDate(expected)).toBe('2026-11-30');
    });
  }

  it('finds the date inside longer instructions text', () => {
    expect(extractAvailableDateFromText('Take 1 tablet by mouth twice daily. DNF until 11/30/26. Qty 60')).toBe('11/30/26');
  });

  it('a DNF phrase with no date is NOT an available date (and no other date is borrowed)', () => {
    expect(extractAvailableDateFromText('DNF')).toBeUndefined();
    expect(extractAvailableDateFromText('Do not fill until patient calls')).toBeUndefined();
    expect(extractAvailableDateFromText('DNF - written 11/4/26')).toBeUndefined();
    expect(extractAvailableDateFromText('Do not fill after 11/30/26')).toBeUndefined();
  });

  it('"available" without a fill-related phrase is NOT an available-for-fill date', () => {
    expect(extractAvailableDateFromText('Patient not available 11/30/26')).toBeUndefined();
    expect(extractAvailableDateFromText('Patient not available: 11/30/26')).toBeUndefined();
    expect(extractAvailableDateFromText("Patient isn't available 11/30/26")).toBeUndefined();
    expect(extractAvailableDateFromText('Prescriber available 11/30/26 for questions')).toBeUndefined();
    expect(extractAvailableDateFromText('Call back, available on 11/30/26')).toBeUndefined();
  });

  it('a label-style or fill-qualified "Available" still counts, also after a sentence break', () => {
    expect(extractAvailableDateFromText('Call patient. Available: 11/30/26')).toBe('11/30/26');
    expect(extractAvailableDateFromText('Refills as written. Available 11/30/26')).toBe('11/30/26');
    expect(extractAvailableDateFromText('Rx is available for fill on 11/30/26')).toBe('11/30/26');
  });

  it('ambiguous or opposite "do not fill" phrases are NOT available dates', () => {
    expect(extractAvailableDateFromText('Do not fill on 11/30/26')).toBeUndefined();
    expect(extractAvailableDateFromText('Do not fill 11/30/26')).toBeUndefined();
    expect(extractAvailableDateFromText('Do not fill on or after 11/30/26')).toBeUndefined();
    expect(extractAvailableDateFromText('DNF on 11/30/26')).toBeUndefined();
    expect(extractAvailableDateFromText('Fill on 11/30/26')).toBeUndefined();
  });

  it('returns undefined for empty text, an invalid date or unrelated words', () => {
    expect(extractAvailableDateFromText('')).toBeUndefined();
    expect(extractAvailableDateFromText(undefined)).toBeUndefined();
    expect(extractAvailableDateFromText('DNF until 13/45/26')).toBeUndefined();
    expect(extractAvailableDateFromText('Take one tablet daily. Refill 11/30/26')).toBeUndefined();
  });
});

describe('isScheduleII', () => {
  it('recognizes the catalog value "2" and tolerated spellings only', () => {
    for (const v of ['2', 'II', 'CII', 'C2', 'c-2', '2N']) expect(isScheduleII(v)).toBe(true);
    for (const v of ['0', '3', '4', '5', '', null, undefined, '12']) expect(isScheduleII(v as string)).toBe(false);
  });
});

describe('CatalogDataProvider.resolveDeaScheduleByName', () => {
  it('is available on the real provider (missing data degrades to null, never throws)', () => {
    const empty = new CatalogDataProvider('/nonexistent/catalog.json.gz');
    expect(empty.resolveDeaScheduleByName('Zylodrine 10mg Tablet')).toBeNull();
  });

  // Synthetic nameIndex: every leading-prefix key of every description (as the real build does),
  // so a bare first word reaches plain AND combination products — the exact trap in the real catalog.
  const DESCRIPTIONS: Array<[string, string, string]> = [
    ['99999000101', 'codeine sulfate tablet 30mg', '2'],
    ['99999000201', 'codeine apap tablet 300 30mg', '3'],
    ['99999000301', 'codeine butalbital aspirin caffeine capsule 30mg', '3'],
    ['99999000401', 'codeine guaifenesin syrup 10mg', '5'],
    ['99999000501', 'zylodrine tablet 10mg', '2']
  ];
  const ndcIndex = new Map(
    DESCRIPTIONS.map(([ndc, description, deaSchedule]) => [ndc, { gcn: '1', description, brandGeneric: null, deaSchedule }])
  );
  const nameIndex = new Map<string, string[]>();
  for (const [ndc, description] of DESCRIPTIONS) {
    for (const key of catalogNameIndexKeys(description)) nameIndex.set(key, [...(nameIndex.get(key) ?? []), ndc]);
  }
  const resolve = (name: string) => resolveDeaScheduleByName(name, nameIndex, ndcIndex);

  it('a first-word-only match is NOT accepted when other ingredients follow (combination products)', () => {
    // Index with ONLY plain codeine: before the fix every one of these was answered "2" by the
    // leading "codeine" key (the real-catalog failure). Now: unknown.
    const plainOnly = [DESCRIPTIONS[0] as [string, string, string]];
    const plainIndex = new Map<string, string[]>();
    for (const [ndc, description] of plainOnly) {
      for (const key of catalogNameIndexKeys(description)) plainIndex.set(key, [ndc]);
    }
    for (const name of ['codeine apap', 'codeine butalbital aspirin caffeine', 'codeine guaifenesin', 'codeine acetaminophen']) {
      expect(resolveDeaScheduleByName(name, plainIndex, ndcIndex), name).toBeNull();
    }
    expect(resolveDeaScheduleByName('codeine sulfate 30 mg tablet', plainIndex, ndcIndex)).toBe('2');
  });

  it('combination products present in the index resolve to THEIR OWN schedule, never Schedule II', () => {
    for (const name of ['codeine apap', 'codeine butalbital aspirin caffeine', 'codeine guaifenesin']) {
      expect(isScheduleII(resolve(name)), name).toBe(false);
    }
  });

  it('a name whose key covers the drug (only strength/form words follow) still resolves', () => {
    expect(resolve('zylodrine 10 mg tablet')).toBe('2');
    expect(resolve('Zylodrine Tab 10mg')).toBe('2');
  });

  it('real catalog: combination codeine names are unknown, single-ingredient C2s resolve to Schedule II', () => {
    const real = new CatalogDataProvider();
    for (const combo of ['codeine apap', 'codeine butalbital aspirin caffeine', 'codeine guaifenesin', 'codeine acetaminophen']) {
      expect(real.resolveDeaScheduleByName(combo), combo).toBeNull();
    }
    for (const single of ['oxycodone 10 mg tablet', 'methylphenidate', 'morphine sulfate 15 mg tablet']) {
      expect(isScheduleII(real.resolveDeaScheduleByName(single)), single).toBe(true);
    }
  });

  it('engine: a combination codeine name never triggers the calculation', () => {
    const catalog = new CatalogDataProvider();
    const r = verify(
      { dateWritten: '11/4/26', drug: { name: 'codeine apap' } },
      { dateWritten: '', expirationDate: '2/2/27', drug: { name: 'codeine apap' } },
      provider,
      { evidence: { catalogProvider: catalog } }
    );
    expect(verdictOf(r, 'dateWritten').reasonCode).not.toBe('c2_written_from_expire_match');
  });
});

describe('verify(): Schedule II lookup order is entered NDC, written NDC, then the strict name path', () => {
  // A "Norco-like" combination: its name does not resolve by name, only its NDC identifies it.
  const comboName = { name: 'Zymorco 10-325' };
  const enteredBase = { dateWritten: '', expirationDate: '2/2/27' };
  const source = (drug: { name: string; ndc?: string }) => ({ dateWritten: '11/4/26', drug });
  const calculated = (r: ReturnType<typeof verify>) => verdictOf(r, 'dateWritten').reasonCode === 'c2_written_from_expire_match';

  it('a combo product resolves as C2 from the Pioneer-entered NDC even though the name path knows nothing', () => {
    const r = verify(source(comboName), { ...enteredBase, drug: { ...comboName, ndc: '99999-0001-01' } }, provider, withCatalog);
    expect(calculated(r)).toBe(true);
  });

  it('the same combo with no NDC anywhere is unknown: no calculation', () => {
    const r = verify(source(comboName), { ...enteredBase, drug: comboName }, provider, withCatalog);
    expect(calculated(r)).toBe(false);
  });

  it('entered NDC (C2) wins over a written NDC that is not C2', () => {
    const r = verify(
      source({ ...comboName, ndc: '99999-0002-02' }),
      { ...enteredBase, drug: { ...comboName, ndc: '99999-0001-01' } },
      provider,
      withCatalog
    );
    expect(calculated(r)).toBe(true);
  });

  it('entered NDC (not C2) wins over a written NDC that is C2: no calculation', () => {
    const r = verify(
      source({ ...comboName, ndc: '99999-0001-01' }),
      { ...enteredBase, drug: { ...comboName, ndc: '99999-0002-02' } },
      provider,
      withCatalog
    );
    expect(calculated(r)).toBe(false);
  });

  it('an entered NDC the catalog does not know falls back to the written NDC', () => {
    const r = verify(
      source({ ...comboName, ndc: '99999-0001-01' }),
      { ...enteredBase, drug: { ...comboName, ndc: '99999-7777-77' } },
      provider,
      withCatalog
    );
    expect(calculated(r)).toBe(true);
  });

  it('a C3/C4 entered NDC is not C2', () => {
    const r = verify(source(comboName), { ...enteredBase, drug: { ...comboName, ndc: '99999-0003-03' } }, provider, withCatalog);
    expect(calculated(r)).toBe(false);
  });
});

describe('resolveDeaScheduleByIngredientSet: whole ingredient set, never a partial name', () => {
  // Synthetic rows shaped like the real abbreviated wholesaler descriptions (invented labeler codes).
  const rows: Array<[string, string]> = [
    ['HYDROC APAP TB 10 325MG ZZA100', '2'],
    ['HYDROC B AC TB 5 325 ZZB 500', '2'],
    ['HYDROC ACE O SOL 1 2% ZZC30', '0'], // hydrocortisone acetate: looks like HYDROC + ACE
    ['OXYCOD APAP TB 10 325MG ZZA100', '2'],
    ['OXYCODONE APAP 7.5 325 ZZD500', '0'], // data glitch row: a different strength
    ['AMPHET MIX SLT TB 20MG ZZA100@', '2'],
    ['AMPHET COMBO TAB 20MG ZZE', '2'],
    ['FENTAN TRN PTCH 25MCG H ZZF5', '2'],
    ['FENTANYL TDS 25MCG HR ZZG 5@', '2'],
    ['METHYLPH ER TAB 36MG ZZH 100@', '2'],
    ['ACETAM COD TB300 30MG ZZA 100', '3'],
    ['APAP COD TB 300 15MG ZZI', '3'],
    ['BUT ASP CAF COD PHO CP', '3'],
    ['BUT APAP CAF COD CP 50 300 40 30 ZZJ', '3'],
    ['COD GUA 10-100MG 5MLMETH120ML@', '5'],
    ['CODEINE SU TB15MG ZZK100', '2'],
    ['MIXPROD APAP COD TB 300 60MG ZZL', '3'],
    ['MIXPROD APAP COD TB 300 60MG ZZM', '2'] // synthetic disagreement for the mixed rule
  ];
  const ndcIndex = new Map<string, { gcn: string | null; description: string; brandGeneric: 'brand' | 'generic' | null; deaSchedule: string | null }>(
    rows.map(([description, deaSchedule], i) => [String(10000000000 + i), { gcn: null, description, brandGeneric: 'generic', deaSchedule }])
  );
  const sched = (name: string) => resolveDeaScheduleByIngredientSet(name, ndcIndex);

  it('resolves the combination and single-ingredient C2 shapes from the whole ingredient set', () => {
    expect(sched('hydrocodone/apap 10-325')).toBe('2');
    expect(sched('Hydrocodone Bitartrate and Acetaminophen 5-325 mg')).toBe('2');
    expect(sched('oxycodone/APAP 10-325')).toBe('2');
    expect(sched('dextroamphetamine amphetamine 20 mg')).toBe('2');
    expect(sched('fentanyl 25 mcg/hr patch')).toBe('2');
    expect(sched('methylphenidate ER 36 mg')).toBe('2');
  });

  it('a stated strength excludes the look-alike rows (hydrocortisone, the odd-strength glitch row)', () => {
    expect(sched('oxycodone/APAP 7.5-325')).toBe('0');
    expect(sched('oxycodone/APAP 10-325')).toBe('2');
  });

  it('codeine combinations are never Schedule II', () => {
    for (const name of ['acetaminophen/codeine 300-30', 'apap with codeine', 'butalbital/apap/caffeine/codeine', 'butalbital aspirin caffeine codeine', 'guaifenesin/codeine']) {
      expect(isScheduleII(sched(name)), name).toBe(false);
    }
    expect(sched('acetaminophen/codeine 300-30')).toBe('3');
    expect(sched('guaifenesin/codeine')).toBe('5');
  });

  it('an ingredient set is not matched by a subset or superset name', () => {
    expect(sched('oxycodone')).toBeNull(); // no single-ingredient oxycodone row: the combos must not answer
    expect(sched('hydrocodone')).toBeNull();
    expect(sched('codeine apap guaifenesin')).toBeNull();
    expect(sched('codeine')).toBe('2'); // the single-ingredient codeine row
  });

  it('mixed schedules among the matches are unknown', () => {
    expect(sched('mixprod apap codeine 300-60')).toBeNull(); // unknown word
    expect(sched('acetaminophen codeine 300-60')).toBeNull(); // 3 vs 2 across two matching rows
    expect(sched('oxycodone/APAP')).toBeNull(); // no strength: 2 and 0 both match
  });

  it('brand names and unrecognised words stay unknown', () => {
    for (const name of ['Norco 10-325', 'Percocet 10-325', 'Adderall 20 mg', 'hydrocodone/apap zorbex', '', '10 mg']) {
      expect(sched(name), name).toBeNull();
    }
  });

  it('real catalog: the target combination names resolve to C2 and the codeine combinations do not', () => {
    const real = new CatalogDataProvider();
    for (const name of [
      'hydrocodone/apap 10-325',
      'oxycodone/APAP 10-325',
      'dextroamphetamine amphetamine 20 mg',
      'fentanyl 25 mcg/hr patch',
      'methylphenidate ER 36 mg'
    ]) {
      expect(isScheduleII(real.resolveDeaScheduleByIngredientSet(name)), name).toBe(true);
    }
    for (const name of ['acetaminophen/codeine', 'acetaminophen/codeine 300-30', 'butalbital/apap/caffeine/codeine', 'guaifenesin/codeine']) {
      expect(isScheduleII(real.resolveDeaScheduleByIngredientSet(name)), name).toBe(false);
    }
    for (const brand of ['Norco 10-325', 'Percocet 10-325', 'Adderall 20 mg']) {
      expect(real.resolveDeaScheduleByIngredientSet(brand), brand).toBeNull();
    }
  });
});

describe('verify(): combination names resolve through the whole ingredient set', () => {
  const real = new CatalogDataProvider();
  const withReal: VerifyOptions = { evidence: { catalogProvider: real } };
  const calculated = (r: ReturnType<typeof verify>) => verdictOf(r, 'dateWritten').reasonCode === 'c2_written_from_expire_match';
  const entered = (name: string) => ({ dateWritten: '', expirationDate: '2/2/27', drug: { name } });
  const written = (name: string) => ({ dateWritten: '11/4/26', drug: { name } });

  it('a hydrocodone/APAP combination (no NDC) now calculates', () => {
    expect(calculated(verify(written('Hydrocodone/APAP 10-325 tablet'), entered('hydrocodone bitartrate and acetaminophen 10-325 mg tab'), provider, withReal))).toBe(true);
  });

  it('the Pioneer-entered name wins over the Rx name', () => {
    expect(calculated(verify(written('guaifenesin/codeine'), entered('oxycodone/APAP 10-325'), provider, withReal))).toBe(true);
    expect(calculated(verify(written('oxycodone/APAP 10-325'), entered('guaifenesin/codeine'), provider, withReal))).toBe(false);
  });

  it('the Rx name decides when the entered name is unknown', () => {
    expect(calculated(verify(written('oxycodone/APAP 10-325'), entered('Zorbex'), provider, withReal))).toBe(true);
  });

  it('codeine combinations and brand names never calculate', () => {
    for (const name of ['acetaminophen/codeine 300-30', 'butalbital/apap/caffeine/codeine', 'guaifenesin/codeine', 'Norco 10-325']) {
      expect(calculated(verify(written(name), entered(name), provider, withReal)), name).toBe(false);
    }
  });

  it('an NDC lookup still wins over the ingredient-set step', () => {
    const r = verify(
      written('oxycodone/APAP 10-325'),
      { dateWritten: '', expirationDate: '2/2/27', drug: { name: 'oxycodone/APAP 10-325', ndc: '99999-0002-02' } },
      provider,
      { evidence: { catalogProvider: { ...fakeCatalog, resolveDeaScheduleByIngredientSet: (n) => real.resolveDeaScheduleByIngredientSet(n) } } }
    );
    expect(calculated(r)).toBe(false);
  });
});

describe('verify(): C2 written date calculated from Expire', () => {
  const base = {
    source: { dateWritten: '11/4/26', drug: C2_DRUG },
    entered: { dateWritten: '', expirationDate: '2/2/27', drug: { name: 'Zylodrine 10mg Tablet' } }
  };

  it('END-TO-END GREEN: Pioneer written blank, Expire 2/2/27, C2, Rx written 11/4/26', () => {
    const v = verdictOf(verify(base.source, base.entered, provider, withCatalog), 'dateWritten');
    expect(v.status).toBe('green');
    expect(v.reasonCode).toBe('c2_written_from_expire_match');
    expect(v.explanation).toContain('calculated from Expire');
  });

  it('END-TO-END RED: calculated written date differs from the Rx written date', () => {
    const v = verdictOf(verify({ ...base.source, dateWritten: '11/9/26' }, base.entered, provider, withCatalog), 'dateWritten');
    expect(v.status).toBe('red');
    expect(v.explanation).toContain('11/4/2026');
    expect(v.explanation).toContain('11/9/2026');
  });

  it('identifies the C2 by drug name when the Rx has no catalog NDC', () => {
    const v = verdictOf(
      verify({ dateWritten: '11/4/26', drug: { name: 'Zylodrine 10mg Tablet' } }, base.entered, provider, withCatalog),
      'dateWritten'
    );
    expect(v.status).toBe('green');
  });

  it('NO calculation when Pioneer shows a written date (normal comparison, even with Expire present)', () => {
    const v = verdictOf(
      verify(base.source, { ...base.entered, dateWritten: '11/9/26' }, provider, withCatalog),
      'dateWritten'
    );
    expect(v.status).toBe('red');
    expect(v.reasonCode).toBe('date_mismatch');
    const ok = verdictOf(verify(base.source, { ...base.entered, dateWritten: '11/4/26' }, provider, withCatalog), 'dateWritten');
    expect(ok.status).toBe('green');
    expect(ok.reasonCode).toBe('exact_match');
  });

  it('NO calculation for a non-C2 drug (stays yellow not_provided as today)', () => {
    const nonC2 = { dateWritten: '11/4/26', drug: { name: 'Quillamine 5mg Tablet', ndc: '99999-0002-02' } };
    const v = verdictOf(verify(nonC2, { ...base.entered, drug: { name: 'Quillamine 5mg Tablet' } }, provider, withCatalog), 'dateWritten');
    expect(v.status).toBe('yellow');
    expect(v.reasonCode).toBe('not_provided');
  });

  it('NO calculation for a Schedule IV drug', () => {
    const c4 = { dateWritten: '11/4/26', drug: { name: 'Anything', ndc: '99999-0003-03' } };
    const v = verdictOf(verify(c4, base.entered, provider, withCatalog), 'dateWritten');
    expect(v.status).toBe('yellow');
    expect(v.reasonCode).toBe('not_provided');
  });

  it('NO calculation when the drug cannot be matched (unknown schedule stays yellow)', () => {
    const unmatched = { dateWritten: '11/4/26', drug: { name: 'Totally Unknown Drug 1mg' } };
    const v = verdictOf(
      verify(unmatched, { ...base.entered, drug: { name: 'Totally Unknown Drug 1mg' } }, provider, withCatalog),
      'dateWritten'
    );
    expect(v.status).toBe('yellow');
    expect(v.reasonCode).toBe('not_provided');
  });

  it('NO calculation without catalog evidence at all', () => {
    const v = verdictOf(verify(base.source, base.entered, provider), 'dateWritten');
    expect(v.status).toBe('yellow');
  });

  it('NO calculation when Expire is blank', () => {
    const v = verdictOf(verify(base.source, { ...base.entered, expirationDate: '' }, provider, withCatalog), 'dateWritten');
    expect(v.status).toBe('yellow');
    expect(v.reasonCode).toBe('not_provided');
  });
});

describe('verify(): available-for-fill date row', () => {
  const c2 = { drug: C2_DRUG, dateWritten: '11/4/26' };
  const enteredC2 = { dateWritten: '', expirationDate: '2/2/27', drug: { name: 'Zylodrine 10mg Tablet' } };

  it('GREEN when the Rx "Available:" label date matches the date entered in Pioneer', () => {
    const r = verify({ ...c2, availableDate: '11/30/26' }, { ...enteredC2, availableDate: '11/30/2026' }, provider, withCatalog);
    expect(verdictOf(r, 'availableDate').status).toBe('green');
    expect(verdictOf(r, 'dateWritten').status).toBe('green');
  });

  it('RED when the dates differ', () => {
    const r = verify({ ...c2, availableDate: '11/30/26' }, { ...enteredC2, availableDate: '12/30/2026' }, provider, withCatalog);
    expect(verdictOf(r, 'availableDate').status).toBe('red');
  });

  it('finds the Rx date in the notes', () => {
    const r = verify({ ...c2, notes: 'Please DNF until 11/30/26' }, { ...enteredC2, availableDate: '11/30/2026' }, provider, withCatalog);
    const v = verdictOf(r, 'availableDate');
    expect(v.status).toBe('green');
    expect(v.sourceValue).toBe('11/30/26');
  });

  it('finds the Rx date in the instructions (sig)', () => {
    const r = verify(
      { ...c2, sig: 'Take 1 tablet every 6 hours as needed for pain. Do not fill until 11/30/26' },
      { ...enteredC2, availableDate: '11/30/2026' },
      provider,
      withCatalog
    );
    expect(verdictOf(r, 'availableDate').status).toBe('green');
  });

  it('YELLOW when the Rx has a date and the Pioneer control is FOUND but empty (C2)', () => {
    const r = verify({ ...c2, availableDate: '11/30/26' }, { ...enteredC2, availableDate: '' }, provider, withCatalog);
    const v = verdictOf(r, 'availableDate');
    expect(v.status).toBe('yellow');
    expect(v.explanation).toMatch(/none is entered in PioneerRx/);
  });

  it('NO Available row (never a yellow "none entered") when the Pioneer control was NOT FOUND (C2, label)', () => {
    const r = verify({ ...c2, availableDate: '11/30/26' }, enteredC2, provider, withCatalog);
    expect(r.verdicts.some((v) => v.field === 'availableDate')).toBe(false);
    expect(JSON.stringify(r.verdicts)).not.toMatch(/none is entered in PioneerRx/);
  });

  it('NO Available row when the control was NOT FOUND and the date is in the notes or instructions', () => {
    const fromNotes = verify({ ...c2, notes: 'DNF until 11/30/26' }, { ...enteredC2, availableDate: null }, provider, withCatalog);
    expect(fromNotes.verdicts.some((v) => v.field === 'availableDate')).toBe(false);
    const fromSig = verify({ ...c2, sig: 'Do not fill until 11/30/26' }, enteredC2, provider, withCatalog);
    expect(fromSig.verdicts.some((v) => v.field === 'availableDate')).toBe(false);
  });

  it('a not-found control does not disturb the written-date verdicts', () => {
    const r = verify({ ...c2, availableDate: '11/30/26' }, enteredC2, provider, withCatalog);
    expect(verdictOf(r, 'dateWritten').reasonCode).toBe('c2_written_from_expire_match');
  });

  it('YELLOW when Pioneer has a date but the Rx shows none', () => {
    const r = verify(c2, { ...enteredC2, availableDate: '11/30/2026' }, provider, withCatalog);
    const v = verdictOf(r, 'availableDate');
    expect(v.status).toBe('yellow');
    expect(v.explanation).toMatch(/none was found on the Rx/);
  });

  it('written-date control NOT READ (absent/null, e.g. a failed read): never triggers the calculation', () => {
    const noWritten = { expirationDate: '2/2/27', drug: { name: 'Zylodrine 10mg Tablet' } };
    for (const entered of [noWritten, { ...noWritten, dateWritten: null }]) {
      const v = verdictOf(verify(c2, entered, provider, withCatalog), 'dateWritten');
      expect(v.reasonCode).not.toBe('c2_written_from_expire_match');
      expect(v.reasonCode).not.toBe('c2_written_from_expire_mismatch');
    }
  });

  it('written-date control FOUND and empty ("" or spaces): the calculation runs', () => {
    for (const blank of ['', '   ']) {
      const r = verify(c2, { ...enteredC2, dateWritten: blank }, provider, withCatalog);
      expect(verdictOf(r, 'dateWritten').reasonCode).toBe('c2_written_from_expire_match');
    }
  });

  it('non-C2: an empty ("") and an absent written date produce the same verdict as before', () => {
    const src = { dateWritten: '7/1/2026' };
    const a = verdictOf(verify(src, { dateWritten: '' }, provider), 'dateWritten');
    const b = verdictOf(verify(src, {}, provider), 'dateWritten');
    expect(a.status).toBe(b.status);
    expect(a.reasonCode).toBe(b.reasonCode);
  });

  it('Expire control NOT FOUND (absent/null): no calculation, today\'s written-date behavior', () => {
    const noExpire = { dateWritten: '', drug: { name: 'Zylodrine 10mg Tablet' } };
    for (const entered of [noExpire, { ...noExpire, expirationDate: null }]) {
      const v = verdictOf(verify(c2, entered, provider, withCatalog), 'dateWritten');
      expect(v.reasonCode).not.toBe('c2_written_from_expire_match');
      expect(v.reasonCode).not.toBe('c2_written_from_expire_mismatch');
      expect(v.status).toBe('yellow');
    }
  });

  it('a dateless DNF yields no available row at all', () => {
    const r = verify({ ...c2, notes: 'DNF' }, enteredC2, provider, withCatalog);
    expect(r.verdicts.some((v) => v.field === 'availableDate')).toBe(false);
  });

  it('non-C2, label-only Available date: legacy mirror behavior is unchanged', () => {
    const r = verify({ availableDate: '07/19/2026' }, { dateWritten: '7/19/2026' }, provider);
    const written = verdictOf(r, 'dateWritten');
    expect(written.reasonCode).toBe('available_date_match');
    const row = verdictOf(r, 'availableDate');
    expect(row.status).toBe(written.status);
    expect(row.enteredValue).toBe('7/19/2026');
  });

  it('notes/instructions dates never change the written-date verdict for a non-C2 Rx', () => {
    const r = verify({ dateWritten: '7/1/2026', sig: 'DNF until 7/19/2026' }, { dateWritten: '7/1/2026' }, provider);
    const written = verdictOf(r, 'dateWritten');
    expect(written.status).toBe('green');
    expect(written.reasonCode).toBe('exact_match');
  });
});

describe('parseEscriptOcr keeps the Note text for the engine', () => {
  function row(y: number, tokens: string[]): OcrWord[] {
    return tokens.map((text, i) => ({ text, x: i * 90, y, w: 80, h: 18 }));
  }

  it('puts an inline Note value on record.notes, and the engine reads the DNF date from it', () => {
    const ocr = [
      ...row(100, ['Patient:', 'Test,', 'Case']),
      ...row(120, ['Written:', '11/04/2026']),
      ...row(140, ['Note:', 'DNF', 'until', '11/30/26'])
    ];
    const source = parseEscriptOcr(ocr);
    expect(source.notes).toContain('11/30/26');
    const r = verify(source, { availableDate: '11/30/2026', dateWritten: '11/4/2026' }, provider, withCatalog);
    expect(verdictOf(r, 'availableDate').status).toBe('green');
  });
});
