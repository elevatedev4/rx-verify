/**
 * Whole-ingredient-set matching of a drug NAME against the wholesaler
 * catalog's (heavily abbreviated) product descriptions — used ONLY to find a
 * DEA schedule for the C2 written-date calculation, where a wrong "Schedule
 * II" must never happen.
 *
 * Why not the leading-word name path (resolveDeaScheduleByName): it matches
 * on the first word, so a combination product (hydrocodone/APAP, Norco-style
 * names) never resolves. Here a name is reduced to its SET OF ACTIVE
 * INGREDIENTS (abbreviations folded, salts/forms/strengths dropped) and
 * compared with the SAME set derived from each catalog description. The
 * answer is a schedule only when at least one catalog product has EXACTLY
 * that ingredient set (and, when the name states strengths, those numbers
 * appear in the description in order) and EVERY such product carries the
 * same schedule. Anything else — no match, mixed schedules — is unknown (null).
 *
 * Safety rules:
 *  - Query side is strict: a word that is not a known ingredient/abbreviation
 *    and not a plain strength/form/salt word makes the whole name unknown
 *    (so brand names such as "Norco" stay unknown — the catalog has no
 *    brand -> product mapping, only a brand/generic flag).
 *  - Description side is lenient (labeler codes, pack sizes and unknown words
 *    are ignored) but any product whose recognised ingredients differ from
 *    the query's set simply does not match; a polluting product with the
 *    same recognised set and another schedule makes the answer unknown.
 *
 * Pure and offline (reads the already-loaded catalog index).
 */

import { normalizeDrugNameString } from './index.js';
import type { CatalogEntry } from './catalog-data-format.js';

/** Description/query word -> canonical ingredient. Exact words only (including the truncations seen in real catalog descriptions). */
const ALIASES: Record<string, string> = {};
function alias(canonical: string, ...words: string[]): void {
  for (const w of words) ALIASES[w] = canonical;
}

// Bare "hydroc" is NOT an alias: "HYDROC ACE O SOL" is hydrocortisone acetate. See foldPhrases.
alias('hydrocodone', 'hydrocodone', 'hydrocodon', 'hydrocod');
alias('oxycodone', 'oxycodone', 'oxycodon', 'oxycod', 'oxyco');
alias('acetaminophen', 'acetaminophen', 'acetaminophe', 'acetamin', 'acetam', 'apap', 'paracetamol');
alias('codeine', 'codeine', 'codein', 'cod');
alias('amphetamine', 'amphetamine', 'amphet', 'amphe', 'amph');
alias('dextroamphetamine', 'dextroamphetamine', 'dextroamphet', 'dextroamph');
alias('methylphenidate', 'methylphenidate', 'methylphenidat', 'methylphenid', 'methylphen', 'methylphe', 'methylph');
alias('dexmethylphenidate', 'dexmethylphenidate', 'dexmethylphenid', 'dexmethylph');
alias('fentanyl', 'fentanyl', 'fentany', 'fentan');
alias('morphine', 'morphine', 'morph');
alias('hydromorphone', 'hydromorphone', 'hydromorph', 'hydromor');
alias('oxymorphone', 'oxymorphone', 'oxymorph');
alias('methadone', 'methadone', 'methado');
alias('tapentadol', 'tapentadol', 'tapent');
alias('butalbital', 'butalbital', 'butalb');
alias('aspirin', 'aspirin', 'asa', 'asp');
alias('caffeine', 'caffeine', 'caff', 'caf');
alias('guaifenesin', 'guaifenesin', 'guaif', 'guai', 'gua');
alias('ibuprofen', 'ibuprofen', 'ibupro', 'ibu');
alias('carisoprodol', 'carisoprodol', 'carisop');
alias('promethazine', 'promethazine', 'prometh');
alias('pseudoephedrine', 'pseudoephedrine', 'pseudoeph');
alias('naloxone', 'naloxone', 'naloxon');
alias('buprenorphine', 'buprenorphine', 'buprenorph', 'bupren');

/** Words that carry no ingredient: dose forms, units, salts, release qualifiers, connectors. */
const NOISE = new Set([
  'mg', 'mcg', 'ml', 'g', 'gm', 'hr', 'h', 'hour', 'hours', 'per', 'and', 'with', 'w', 'the', 'of', 'in',
  'tablet', 'tablets', 'tab', 'tabs', 'tb', 'capsule', 'capsules', 'cap', 'caps', 'cp', 'patch', 'patches', 'ptch', 'transdermal', 'system',
  'film', 'solution', 'syrup', 'suspension', 'oral', 'powder',
  'hcl', 'hci', 'hydrochloride', 'sulfate', 'sulphate', 'sulf', 'bitartrate', 'tartrate', 'phosphate', 'citrate', 'succinate',
  'saccharate', 'aspartate', 'sodium', 'dihydrate', 'monohydrate', 'b',
  'er', 'xr', 'sr', 'cr', 'la', 'ir', 'dr', 'ec', 'odt', 'xl', 'cd', 'chewable', 'extended', 'release', 'immediate', 'delayed',
  'mixed', 'salts', 'salt', 'combo'
]);

/**
 * Folds multi-word catalog shorthand into plain words BEFORE tokenizing
 * (applied to descriptions and queries alike).
 */
function foldPhrases(text: string): string {
  let t = text;
  // "AMPHET MIX SLT", "AMPHET MIXSLT", "AMPHET SALT", "AMPH DEXTR SALT", "AMPHET COMBO" = mixed amphetamine salts.
  t = t.replace(/\bamphe?t?\w*\s+(?:mix\s*s(?:a)?lts?|mixed\s+salts?|salts?|combo)\b/g, 'amphetamine dextroamphetamine ');
  t = t.replace(/\bamph\s+dextr\w*\s+salts?\b/g, 'amphetamine dextroamphetamine ');
  t = t.replace(/\bamphe\s+dextro\s+salts?\b/g, 'amphetamine dextroamphetamine ');
  // "HYDROC" is hydrocodone only beside a hydrocodone partner (APAP, "B AC", ibuprofen, homatropine, ER).
  t = t.replace(/\bhydroc(?=\s+(?:apap|acetam|b\s+ac|ibu|homat|er\b))/g, 'hydrocodone');
  // "HYDROC B AC", "OXYCO B ACE": bitartrate + acetaminophen shorthand.
  t = t.replace(/\b(hydroc\w*|oxyc\w*)\s+b\s+ac(?:e|et)?\b/g, '$1 acetaminophen ');
  // Ambiguous short forms only count in their drug context.
  t = t.replace(/\bacet(?=\s+cod)/g, 'acetaminophen');
  t = t.replace(/\bbut(?=\s+(?:asp|apap|acet|caf))/g, 'butalbital');
  t = t.replace(/\bmethylp(?=\s+(?:er|hcl|hci|cd|chw|la)\b)/g, 'methylphenidate');
  return t;
}

interface ParsedName {
  /** Canonical ingredient set, sorted and joined; '' when none. */
  key: string;
  /** Numbers in order of appearance (strengths and, in descriptions, pack sizes). */
  numbers: number[];
  /** True when every alphabetic word was an ingredient or noise (only meaningful for a query). */
  allKnown: boolean;
}

function parseName(raw: string): ParsedName {
  const text = foldPhrases(normalizeDrugNameString(raw.replace(/[@#]/g, " ")).toLowerCase());
  const numbers = (text.match(/\d+(?:\.\d+)?/g) ?? []).map(Number);
  const words = text.split(/[^a-z]+/).filter(Boolean);
  const set = new Set<string>();
  let allKnown = true;
  for (const w of words) {
    const canonical = ALIASES[w];
    if (canonical) set.add(canonical);
    else if (!NOISE.has(w)) allKnown = false;
  }
  return { key: [...set].sort().join('+'), numbers, allKnown };
}

/** True when `needle` appears in `hay` as a contiguous run of equal numbers. */
function containsRun(hay: number[], needle: number[]): boolean {
  if (needle.length === 0) return true;
  for (let i = 0; i + needle.length <= hay.length; i++) {
    if (needle.every((n, j) => hay[i + j] === n)) return true;
  }
  return false;
}

interface IndexedProduct {
  numbers: number[];
  schedule: string | null;
}

const indexCache = new WeakMap<Map<string, CatalogEntry>, Map<string, IndexedProduct[]>>();

function buildIndex(ndcIndex: Map<string, CatalogEntry>): Map<string, IndexedProduct[]> {
  const cached = indexCache.get(ndcIndex);
  if (cached) return cached;
  const index = new Map<string, IndexedProduct[]>();
  for (const entry of ndcIndex.values()) {
    const parsed = parseName(entry.description);
    if (!parsed.key) continue;
    const list = index.get(parsed.key) ?? [];
    list.push({ numbers: parsed.numbers, schedule: entry.deaSchedule });
    index.set(parsed.key, list);
  }
  indexCache.set(ndcIndex, index);
  return index;
}

/**
 * The DEA schedule shared by EVERY catalog product whose active-ingredient
 * set equals the one named (see the file doc), or null when the name has an
 * unrecognised word, matches nothing, or the matches disagree.
 */
export function resolveDeaScheduleByIngredientSet(rawName: string, ndcIndex: Map<string, CatalogEntry>): string | null {
  const query = parseName(rawName);
  if (!query.key || !query.allKnown) return null;
  const products = buildIndex(ndcIndex).get(query.key);
  if (!products) return null;
  const matches = products.filter((p) => containsRun(p.numbers, query.numbers));
  if (matches.length === 0) return null;
  const schedules = new Set(matches.map((p) => p.schedule));
  if (schedules.size !== 1) return null;
  const only = [...schedules][0];
  return typeof only === 'string' && only.length > 0 ? only : null;
}
