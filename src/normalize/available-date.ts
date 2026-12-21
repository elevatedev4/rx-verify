/**
 * Finds an "available for fill" date in free text from the Rx — the
 * notes or the instructions/directions (Will, HQ MSG#2055, 2026-12-21).
 *
 * Recognized (case-insensitive) phrases, each followed by a date:
 *   "Available: 11/30/26"            "Available for fill on 11/30/26"
 *   "Available 11/30/26" / "Available on 11/30/26" ONLY at the start of the
 *     text or of a sentence (a mid-sentence "available" is too common:
 *     "patient not available 11/30/26" is NOT an available-for-fill date)
 *   "DNF 11/30/26"                   "DNF until / before / prior to / til 11/30/26"
 *   "Do not fill until / before / prior to 11/30/26"
 *   "Not to be filled before / until / prior to 11/30/26"
 *   "NTB 11/30/26"                   "Fill on or after 11/30/26"
 *   "Earliest fill date 11/30/26"
 * Deliberately NOT recognized because they are ambiguous or mean the
 * opposite: "Do not fill on 11/30/26", "Do not fill 11/30/26",
 * "Do not fill on or after 11/30/26", "Do not fill after 11/30/26",
 * "Fill on 11/30/26", a negated "not available ...".
 * A DNF phrase with NO date after it is not an available date (returns
 * undefined) — never guessed from some other date in the text.
 *
 * Date shapes: M/D/YY, M/D/YYYY (also with '-' or '.' separators),
 * YYYY-MM-DD and "Nov 30, 2026". The returned text keeps the date as
 * written except '-'/'.' separators in the numeric form become '/', so
 * the engine's date parser (normalize/date.ts) accepts it.
 */

import { parseDate } from './date.js';

const NUMERIC_DATE = String.raw`\d{1,2}[\/.\-]\d{1,2}[\/.\-]\d{2,4}`;
const ISO_DATE = String.raw`\d{4}-\d{1,2}-\d{1,2}`;
const MONTH_DATE = String.raw`[A-Za-z]{3,9}\.?\s+\d{1,2},?\s+\d{4}`;
const DATE = `(${ISO_DATE}|${NUMERIC_DATE}|${MONTH_DATE})`;

/** A colon/dash/equals separator. */
const SEP = String.raw`\s*[:\-=]\s*`;
/** Words meaning "not before": the only connectors allowed after a do-not-fill phrase. */
const NOT_BEFORE = String.raw`(?:until|till|til|before|prior\s+to)`;
/** Not preceded by "not"/"n't"/"never" ("Patient not available ..."). */
const NOT_NEGATED = String.raw`(?<!\b(?:not|never)\s+)(?<!n['’]t\s+)`;
/** Start of the text or of a sentence/line. */
const SENTENCE_START = String.raw`(?<=^\s*|[.;!?\n]\s*)`;

const PATTERNS: RegExp[] = [
  // "Available: 11/30/26" (label form, anywhere, not negated)
  `${NOT_NEGATED}\\bavail(?:able|\\.)?${SEP}${DATE}`,
  // "Available for fill on 11/30/26", "Avail date: ...", "Available to fill after ..."
  `${NOT_NEGATED}\\bavail(?:able|\\.)?\\s+(?:for\\s+fill|to\\s+fill|fill|date)(?:${SEP}|\\s+(?:(?:on|is|after)\\s+)?)${DATE}`,
  // "Available 11/30/26", "Available on 11/30/26" at the start of the text or a sentence only
  `${SENTENCE_START}avail(?:able|\\.)?\\s+(?:(?:on|after)\\s+)?${DATE}`,
  // "DNF 11/30/26", "DNF: ...", "DNF until ...", "D.N.F. before ..."
  `\\bd\\.?n\\.?f\\.?(?:${SEP}|\\s+(?:${NOT_BEFORE}\\s+)?)${DATE}`,
  // "Do not fill until ...", "Don't dispense before ..." — a not-before word (or a colon) is REQUIRED
  `\\bdo(?:\\s+not|n['’]?t)\\s+(?:fill|dispense)(?:\\s+(?:this|rx|script|prescription))?(?:${SEP}|\\s+${NOT_BEFORE}\\s+)${DATE}`,
  // "Not to be filled before ...", "Not to be dispensed until ..."
  `\\bnot\\s+to\\s+be\\s+(?:filled|dispensed)(?:${SEP}|\\s+${NOT_BEFORE}\\s+)${DATE}`,
  // "NTB 11/30/26"
  `\\bntb\\b(?:${SEP}|\\s+)${DATE}`,
  // "Fill on or after 11/30/26", "May fill after ..." (never "do not fill ...")
  `(?<!\\bnot\\s+)\\bfill\\s+(?:on\\s+or\\s+after|after)\\s+${DATE}`,
  // "Earliest fill date 11/30/26", "Earliest fill: ...", "Earliest fill on ..."
  `\\bearliest\\s+(?:fill|dispense)(?:\\s+date)?(?:${SEP}|\\s+(?:(?:on|is)\\s+)?)${DATE}`
].map((source) => new RegExp(source, 'gi'));

function normalizeMatchedDate(raw: string): string | null {
  let text = raw.trim();
  // Numeric forms with '-' or '.' separators -> '/', but leave ISO alone.
  if (!/^\d{4}-/.test(text) && /^\d{1,2}[.\-]\d{1,2}[.\-]\d{2,4}$/.test(text)) {
    text = text.replace(/[.\-]/g, '/');
  }
  return parseDate(text) ? text : null;
}

/**
 * First available-for-fill date found in `text` (earliest position wins
 * when several phrases match), or undefined when none.
 */
export function extractAvailableDateFromText(text: string | null | undefined): string | undefined {
  if (!text || !text.trim()) return undefined;
  let best: { index: number; value: string } | undefined;
  for (const pattern of PATTERNS) {
    pattern.lastIndex = 0;
    let m: RegExpExecArray | null;
    while ((m = pattern.exec(text)) !== null) {
      const value = normalizeMatchedDate(m[1] as string);
      if (value) {
        if (!best || m.index < best.index) best = { index: m.index, value };
        break;
      }
      if (m[0].length === 0) pattern.lastIndex++;
    }
  }
  return best?.value;
}
