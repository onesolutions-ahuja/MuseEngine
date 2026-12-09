// Local (client-side) checks for VB6-style user code.
// These run instantly in the editor, with no API call. They are a first
// pass only: the real compile check happens server-side (see MERGE-NOTES.md
// for the expected POST /api/studio/compile shape). This file must NOT call
// any API and must NOT touch src/Shared/CodeEngine.

import { FORBIDDEN_WORDS } from '../design-model'

export type LocalProblemKind =
  | 'forbidden-word'
  | 'bad-binding'
  | 'unmatched-quote'
  | 'unmatched-bracket'
  | 'broken-page'
  | 'unclosed-block'

export interface LocalProblem {
  /** 1-based line number in the edited code. */
  line: number
  kind: LocalProblemKind
  message: string
}

/** Page-navigation calls the editor recognises, e.g. ShowPage "Checkout". */
const PAGE_CALLS = ['ShowPage', 'GoToPage', 'NavigateTo', 'OpenPage', 'LoadPage']

const BRACKET_PAIRS: Record<string, string> = { '(': ')', '[': ']', '{': '}' }
const OPENERS = Object.keys(BRACKET_PAIRS)
const CLOSERS = Object.values(BRACKET_PAIRS)

/** True when an @ path is well formed: @root.field[.field...], no gaps. */
export function isWellFormedBinding(value: string): boolean {
  if (!value.startsWith('@') || value.length < 2) return false
  if (/\s/.test(value)) return false
  const parts = value.slice(1).split('.')
  return parts.every((p) => /^[A-Za-z_][A-Za-z0-9_]*$/.test(p))
}

function stripStrings(line: string): string {
  // Remove "..." string literals so brackets/quotes inside them are not counted.
  return line.replace(/"[^"]*"/g, '""')
}

function checkLine(
  line: string,
  lineNo: number,
  pageNames: ReadonlySet<string>,
  problems: LocalProblem[],
): void {
  // Forbidden words (whole word, case-insensitive).
  for (const word of FORBIDDEN_WORDS) {
    if (new RegExp(`\\b${word}\\b`, 'i').test(line)) {
      problems.push({
        line: lineNo,
        kind: 'forbidden-word',
        message: `"${word}" is not allowed in app code.`,
      })
    }
  }

  // Unmatched double quote on this line.
  const quoteCount = (line.match(/"/g) ?? []).length
  if (quoteCount % 2 !== 0) {
    problems.push({
      line: lineNo,
      kind: 'unmatched-quote',
      message: 'Unmatched " — a text value is missing its closing quote.',
    })
  }

  // Malformed @ paths, e.g. @sale..item, @sale. , @sale item.
  const atTokens = line.match(/@[^\s,);\]'"=<>+\-*/&]+/g) ?? []
  for (const token of atTokens) {
    const clean = token.replace(/[.,;:]+$/, (m) => (m === '.' ? m : ''))
    if (!isWellFormedBinding(clean)) {
      problems.push({
        line: lineNo,
        kind: 'bad-binding',
        message: `"${token}" is not a valid data link. Use @object.field, e.g. @sale.item.categoryname.`,
      })
    }
  }

  // Broken page links: ShowPage "Name" / GoToPage "Name" / etc.
  for (const fn of PAGE_CALLS) {
    const re = new RegExp(`\\b${fn}\\s+"([^"]*)"`, 'i')
    const m = line.match(re)
    if (m && !pageNames.has(m[1])) {
      problems.push({
        line: lineNo,
        kind: 'broken-page',
        message: `Page "${m[1]}" does not exist. Publish will block this link.`,
      })
    }
  }

  // Unmatched brackets, ignoring anything inside string literals.
  const code = stripStrings(line)
  const stack: string[] = []
  for (const ch of code) {
    if (OPENERS.includes(ch)) stack.push(ch)
    else if (CLOSERS.includes(ch)) {
      const open = stack.pop()
      if (!open || BRACKET_PAIRS[open] !== ch) {
        problems.push({
          line: lineNo,
          kind: 'unmatched-bracket',
          message: `Unmatched "${ch}" on this line.`,
        })
        return
      }
    }
  }
  if (stack.length > 0) {
    problems.push({
      line: lineNo,
      kind: 'unmatched-bracket',
      message: `Missing closing "${BRACKET_PAIRS[stack[stack.length - 1]]}" on this line.`,
    })
  }
}

/**
 * Check one event's code and return every problem found, with line numbers.
 * `pageNames` is the set of page names in the app, used for broken-link checks.
 */
export function checkCode(code: string, pageNames: ReadonlySet<string>): LocalProblem[] {
  const problems: LocalProblem[] = []
  const lines = code.split('\n')
  lines.forEach((line, i) => checkLine(line, i + 1, pageNames, problems))

  // Unclosed blocks across the whole event: If/End If, For/Next, Sub/End Sub.
  const blockPairs: Array<[RegExp, RegExp, string]> = [
    [/\bIf\b.*\bThen\b/i, /\bEnd\s+If\b/i, 'If … Then'],
    [/\bFor\b/i, /\bNext\b/i, 'For'],
    [/\bSub\b/i, /\bEnd\s+Sub\b/i, 'Sub'],
  ]
  for (const [openRe, closeRe, label] of blockPairs) {
    let depth = 0
    let firstOpen = 0
    lines.forEach((line, i) => {
      const text = stripStrings(line)
      // Test the closing line first: "End Sub" contains "Sub" too.
      if (closeRe.test(text)) {
        depth = Math.max(0, depth - 1)
      } else if (openRe.test(text)) {
        if (depth === 0) firstOpen = i + 1
        depth += 1
      }
    })
    if (depth > 0) {
      problems.push({
        line: firstOpen,
        kind: 'unclosed-block',
        message: `"${label}" is not closed. Add the matching End line.`,
      })
    }
  }
  return problems
}

/** Line numbers (1-based) in `code` that have at least one local problem. */
export function problemLines(code: string, pageNames: ReadonlySet<string>): Set<number> {
  return new Set(checkCode(code, pageNames).map((p) => p.line))
}
