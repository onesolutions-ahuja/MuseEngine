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
  | 'unknown-type'
  | 'missing-type'
  | 'undeclared-variable'

/** The types VB6 knows, exactly as the server compiler checks them. */
export const KNOWN_VB_TYPES = [
  'String', 'Integer', 'Long', 'Single', 'Double', 'Boolean',
  'Date', 'Variant', 'Object', 'Decimal', 'Currency', 'Byte',
] as const

/** Small edit distance, for "did you mean" on a misspelled type. */
function editDistance(a: string, b: string): number {
  const d: number[][] = Array.from({ length: a.length + 1 }, (_, i) => [i, ...Array(b.length).fill(0)])
  for (let j = 0; j <= b.length; j++) d[0][j] = j
  for (let i = 1; i <= a.length; i++) {
    for (let j = 1; j <= b.length; j++) {
      d[i][j] = Math.min(
        d[i - 1][j] + 1,
        d[i][j - 1] + 1,
        d[i - 1][j - 1] + (a[i - 1] === b[j - 1] ? 0 : 1),
      )
    }
  }
  return d[a.length][b.length]
}

function closestType(word: string): string | null {
  const lower = word.toLowerCase()
  let best: string | null = null
  let bestDist = 3
  for (const t of KNOWN_VB_TYPES) {
    const dist = editDistance(lower, t.toLowerCase())
    if (dist < bestDist) {
      bestDist = dist
      best = t
    }
  }
  return best
}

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

  // Dim / Const declarations — the check the old editor missed, so
  // "Dim A As constan" showed 0 problems. VB6 types are only:
  // String, Integer, Long, Single, Double, Boolean, Date, Variant,
  // Object, Decimal, Currency, Byte. "Constant" is NOT a type:
  // a fixed value is "Const A = 1", a variable is "Dim A As Integer".
  const dimMatch = line.match(/\bDim\s+(.+)$/i)
  if (dimMatch) {
    const rest = dimMatch[1]
    if (/\bAs\s+New\b/i.test(rest)) {
      problems.push({
        line: lineNo,
        kind: 'unknown-type',
        message: '"Dim As New" is not supported. Create the value with an assignment instead.',
      })
    } else if (/\bAs\s*$/i.test(rest)) {
      problems.push({
        line: lineNo,
        kind: 'missing-type',
        message: '"Dim … As" needs a type, e.g. Dim A As Integer.',
      })
    } else {
      const asMatch = rest.match(/\bAs\s+([A-Za-z_][A-Za-z0-9_]*)/i)
      if (asMatch) {
        const typeWord = asMatch[1]
        if (!KNOWN_VB_TYPES.some((t) => t.toLowerCase() === typeWord.toLowerCase())) {
          const lower = typeWord.toLowerCase()
          let message: string
          if (lower.startsWith('const')) {
            message = `"${typeWord}" is not a type. For a fixed value use "Const A = 1". For a variable use "Dim A As Integer".`
          } else {
            const suggestion = closestType(typeWord)
            message = `"${typeWord}" is not a known type. Use String, Integer, Long, Double, Boolean, Date, Decimal or Object.${suggestion ? ` Did you mean "${suggestion}"?` : ''}`
          }
          problems.push({ line: lineNo, kind: 'unknown-type', message })
        }
      }
    }
  }
  const constMatch = line.match(/^\s*Const\s+([A-Za-z_][A-Za-z0-9_]*)\s*$/i)
  if (constMatch) {
    problems.push({
      line: lineNo,
      kind: 'missing-type',
      message: `"Const ${constMatch[1]}" needs a value, e.g. Const ${constMatch[1]} = 1.`,
    })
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
 * `componentNames` is the set of component names (Button1, Text1 …) — in
 * VB6 those are objects you can write to, so they are never "undeclared".
 * This runs instantly in the browser, with no server call, so a wrong
 * Dim still shows red even when the API is down (Request failed 500).
 */
export function checkCode(
  code: string,
  pageNames: ReadonlySet<string>,
  componentNames: ReadonlySet<string> = new Set(),
  /** Names declared in the page's (General) / (Declarations) section — VB6 lets every event on the page use those. */
  extraDeclared: ReadonlySet<string> = new Set(),
): LocalProblem[] {
  const problems: LocalProblem[] = []
  const lines = code.split('\n')
  lines.forEach((line, i) => checkLine(line, i + 1, pageNames, problems))

  // Undeclared variables: VB6 needs Dim first. Collect every Dim,
  // Const, For-loop variable and Sub/Function parameter in the whole
  // event, then flag an assignment to a name that was never declared.
  // Only assignment targets are checked here, so ordinary calls such
  // as ShowPage "Checkout" or MsgBox "Hi" are never flagged.
  const declared = new Set<string>([...extraDeclared].map((n) => n.toLowerCase()))
  const declaredAt = new Map<string, number>()
  for (const name of extraDeclared) declaredAt.set(name.toLowerCase(), 0)
  const knownWords = new Set(
    [
      'this', 'me', 'true', 'false', 'nothing', 'null',
      'showpage', 'gotopage', 'navigateto', 'openpage', 'loadpage',
      'saverecord', 'set', 'msgbox', 'inputbox', 'today', 'format', 'now',
    ].map((w) => w.toLowerCase()),
  )
  for (const [lineIdx, line] of lines.entries()) {
    const text = stripStrings(line).replace(/'.*$/, '')
    const dim = text.match(/\bDim\s+([A-Za-z_][A-Za-z0-9_]*(?:\s*,\s*[A-Za-z_][A-Za-z0-9_]*)*)/i)
    if (dim) {
      for (const name of dim[1].split(',')) {
        const clean = name.trim().toLowerCase()
        const firstLine = declaredAt.get(clean)
        if (firstLine !== undefined && firstLine > 0) {
          problems.push({
            line: lineIdx + 1,
            kind: 'undeclared-variable',
            message: `"${name.trim()}" is already declared on line ${firstLine}. In VB6 a variable is declared once.`,
          })
        } else if (firstLine === undefined) {
          declaredAt.set(clean, lineIdx + 1)
        }
        declared.add(clean)
      }
    }
    const con = text.match(/\bConst\s+([A-Za-z_][A-Za-z0-9_]*)/i)
    if (con) declared.add(con[1].toLowerCase())
    const forVar = text.match(/\bFor\s+([A-Za-z_][A-Za-z0-9_]*)\s*=/i)
    if (forVar) declared.add(forVar[1].toLowerCase())
    const proc = text.match(/\b(?:Sub|Function)\s+[A-Za-z_][A-Za-z0-9_]*\s*\(([^)]*)\)/i)
    if (proc) {
      for (const param of proc[1].split(',')) {
        const name = param.trim().match(/^([A-Za-z_][A-Za-z0-9_]*)/)
        if (name) declared.add(name[1].toLowerCase())
      }
    }
  }
  const componentLower = new Set([...componentNames].map((n) => n.toLowerCase()))
  lines.forEach((line, i) => {
    const text = stripStrings(line).replace(/'.*$/, '').replace(/@[A-Za-z_][A-Za-z0-9_.]*/g, '')
    const assign = text.match(/^\s*(?:Set\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*(?:\.[A-Za-z_][A-Za-z0-9_]*)?\s*=/)
    if (!assign) return
    const name = assign[1]
    const lower = name.toLowerCase()
    if (declared.has(lower) || knownWords.has(lower) || componentLower.has(lower)) return
    // "End If", "End Sub" and friends are not assignments; the regex
    // above only matches a name followed by "=", so this is a real use.
    problems.push({
      line: i + 1,
      kind: 'undeclared-variable',
      message: `"${name}" is not declared. Add "Dim ${name} As …" first.`,
    })
  })

  // Unclosed blocks across the whole event, checked with a stack the
  // way VB6 reads them: If/End If, ElseIf/Else, For/Next, While/Wend,
  // Do/Loop, Select Case/End Select, Sub/End Sub, Function/End Function,
  // With/End With. A single-line If (code after Then on the same line)
  // does not open a block and needs no End If.
  checkBlocks(lines, problems)
  return problems
}

/** Block structure check: every opener needs its closer, in the right order. */
function checkBlocks(lines: string[], problems: LocalProblem[]): void {
  interface OpenBlock {
    kind: string
    label: string
    closer: string
    line: number
  }
  const stack: OpenBlock[] = []
  const openerFor = (text: string): OpenBlock | null => {
    if (/^If\b.*\bThen\s*$/.test(text)) return { kind: 'If', label: 'If … Then', closer: 'End If', line: 0 }
    if (/^For\b.+\bTo\b/.test(text)) return { kind: 'For', label: 'For', closer: 'Next', line: 0 }
    if (/^While\b/.test(text)) return { kind: 'While', label: 'While', closer: 'Wend', line: 0 }
    if (/^Do\b/.test(text)) return { kind: 'Do', label: 'Do', closer: 'Loop', line: 0 }
    if (/^Select\s+Case\b/.test(text)) return { kind: 'Select', label: 'Select Case', closer: 'End Select', line: 0 }
    if (/^Sub\b/.test(text)) return { kind: 'Sub', label: 'Sub', closer: 'End Sub', line: 0 }
    if (/^Function\b/.test(text)) return { kind: 'Function', label: 'Function', closer: 'End Function', line: 0 }
    if (/^With\b/.test(text)) return { kind: 'With', label: 'With', closer: 'End With', line: 0 }
    return null
  }
  const closerKind = (text: string): string | null => {
    if (/^End\s+If\b/.test(text)) return 'If'
    if (/^Next\b/.test(text)) return 'For'
    if (/^Wend\b/.test(text)) return 'While'
    if (/^Loop\b/.test(text)) return 'Do'
    if (/^End\s+Select\b/.test(text)) return 'Select'
    if (/^End\s+Sub\b/.test(text)) return 'Sub'
    if (/^End\s+Function\b/.test(text)) return 'Function'
    if (/^End\s+With\b/.test(text)) return 'With'
    return null
  }

  lines.forEach((rawLine, i) => {
    const text = stripStrings(rawLine).replace(/'.*$/, '').trim()
    if (text === '') return
    const closer = closerKind(text)
    if (closer) {
      const top = stack[stack.length - 1]
      if (!top) {
        problems.push({
          line: i + 1,
          kind: 'unclosed-block',
          message: `"${text}" has no block to close. There is no ${closer === 'If' ? 'If … Then' : closer} above it.`,
        })
      } else if (top.kind !== closer) {
        problems.push({
          line: i + 1,
          kind: 'unclosed-block',
          message: `"${top.label}" on line ${top.line} is still open. Close it with "${top.closer}" before this line.`,
        })
        stack.pop()
      } else {
        stack.pop()
      }
      return
    }
    if (/^ElseIf\b/.test(text) || /^Else\b/.test(text)) {
      const top = stack[stack.length - 1]
      if (!top || top.kind !== 'If') {
        problems.push({
          line: i + 1,
          kind: 'unclosed-block',
          message: `"${text.split(' ')[0]}" needs an If … Then above it.`,
        })
      }
      return
    }
    if (/^Case\b/.test(text)) {
      const top = stack[stack.length - 1]
      if (!top || top.kind !== 'Select') {
        problems.push({
          line: i + 1,
          kind: 'unclosed-block',
          message: '"Case" needs a Select Case above it.',
        })
      }
      return
    }
    const opener = openerFor(text)
    if (opener) stack.push({ ...opener, line: i + 1 })
  })
  for (const open of stack) {
    problems.push({
      line: open.line,
      kind: 'unclosed-block',
      message: `"${open.label}" on line ${open.line} is not closed. Add "${open.closer}".`,
    })
  }
}

/** Line numbers (1-based) in `code` that have at least one local problem. */
export function problemLines(
  code: string,
  pageNames: ReadonlySet<string>,
  componentNames: ReadonlySet<string> = new Set(),
  extraDeclared: ReadonlySet<string> = new Set(),
): Set<number> {
  return new Set(checkCode(code, pageNames, componentNames, extraDeclared).map((p) => p.line))
}
