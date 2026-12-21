/**
 * Finds an "available for fill" date in free text from the Rx — the
 * notes or the instructions/directions (Will, HQ MSG#2055, 2026-12-21).
 *
 * Recognized (case-insensitive) phrases, each followed by a date:
 *   "Available: 11/30/26"            "Available on 11/30/26"
 *   "DNF 11/30/26"                   "DNF until / before / prior to / til 11/30/26"
 *   "Do not fill until / before / prior to 11/30/26"
 *   "Not to be filled before / until / prior to 11/30/26"
 *   "NTB 11/30/26"                   "Fill on or after 11/30/26"
 *   "Earliest fill date 11/30/26"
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

/** Connector words allowed between a trigger phrase and its date. */
const CONNECTOR = String.raw`(?:\s*[:\-=]\s*|\s+(?:(?:until|till|til|before|prior\s+to|on\s+or\s+after|on|is|date)\s+)*)`;

const TRIGGERS: string[] = [
  // "Available: 11/30/26", "Available for fill on 11/30/26", "Avail date: ..."
  String.raw`\bavail(?:able|\.)?(?:\s+(?:for\s+fill|to\s+fill|fill|date))?`,
  // "DNF 11/30/26", "D.N.F. until ..."
  String.raw`\bd\.?n\.?f\.?(?=[\s:\-=]|$)`,
  // "Do not fill until ...", "Do not dispense before ...", "Don't fill before ..."
  String.raw`\bdo(?:\s+not|n['’]?t)\s+(?:fill|dispense)(?:\s+(?:this|rx|script|prescription))?`,
  // "Not to be filled before ...", "Not to be dispensed until ..."
  String.raw`\bnot\s+to\s+be\s+(?:filled|dispensed)`,
  // "NTB 11/30/26"
  String.raw`\bntb\b`,
  // "Fill on or after 11/30/26", "May fill after ..."
  String.raw`(?<!\bnot\s+)\bfill\s+(?:on\s+or\s+after|after|on)`,
  // "Earliest fill date 11/30/26", "Earliest fill: ..."
  String.raw`\bearliest\s+(?:fill|dispense)(?:\s+date)?`
];

const PATTERNS: RegExp[] = TRIGGERS.map((t) => new RegExp(`${t}${CONNECTOR}${DATE}`, 'gi'));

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
