// VB6 knowledge for the App Studio code editor — pure functions, no
// React, so they can be tested on their own (see the node test in the
// merge notes). This is the VB6 IDE, as it works in VB6 itself:
//
// - Keywords, types and built-in functions you can type.
// - IntelliSense: type a few letters ("Di") and the editor offers the
//   matching word ("Dim"). After a component name and a dot ("Button1.")
//   it offers that component's properties. After "@" it offers @ roots.
// - Auto-close: press Enter after "If … Then" and the editor adds
//   "End If" below, and puts the caret on the empty line between them.
//   Same for For/Next, While/Wend, Do/Loop, Select Case/End Select,
//   Sub/End Sub, Function/End Function, With/End With.
// - Syntax colours: keywords blue, strings red, comments green,
//   numbers and @ bindings purple, types teal.
//
// The server compiler (src/Shared/CodeEngine) is the judge at Publish
// time; this file only drives what you see while typing.

export interface Suggestion {
  label: string
  /** Text inserted when the suggestion is accepted. */
  insert: string
  detail: string
}

export const VB_KEYWORDS = [
  'Dim', 'Const', 'As', 'If', 'Then', 'ElseIf', 'Else', 'End If',
  'For', 'To', 'Step', 'Next', 'While', 'Wend', 'Do', 'Loop', 'Until',
  'Select Case', 'Case', 'End Select', 'Sub', 'End Sub', 'Function',
  'End Function', 'Call', 'Set', 'Let', 'With', 'End With', 'Exit Sub',
  'Exit For', 'Exit Do', 'Return', 'Public', 'Private', 'ReDim',
  'And', 'Or', 'Not', 'Mod', 'Is', 'New', 'ByVal', 'ByRef', 'True', 'False',
  'Nothing', 'Null',
]

export const VB_TYPES = [
  'String', 'Integer', 'Long', 'Single', 'Double', 'Boolean',
  'Date', 'Variant', 'Object', 'Decimal', 'Currency', 'Byte',
]

/** Built-in functions the server compiler knows, with their VB6 meaning. */
export const VB_BUILTINS: { name: string; detail: string }[] = [
  { name: 'MsgBox', detail: 'Show a message: MsgBox "Hi"' },
  { name: 'ShowPage', detail: 'Go to a page: ShowPage "Checkout"' },
  { name: 'Today', detail: "Today's date: Today()" },
  { name: 'Now', detail: 'Date and time now: Now()' },
  { name: 'Format', detail: 'Format a value: Format(Today(), "dd/MM/yyyy")' },
  { name: 'Len', detail: 'Length of text: Len(This.Text)' },
  { name: 'Trim', detail: 'Remove spaces: Trim(This.Text)' },
  { name: 'UCase', detail: 'Upper case: UCase(This.Text)' },
  { name: 'LCase', detail: 'Lower case: LCase(This.Text)' },
  { name: 'Mid', detail: 'Part of text: Mid(This.Text, 1, 3)' },
  { name: 'Left', detail: 'Left part: Left(This.Text, 3)' },
  { name: 'Right', detail: 'Right part: Right(This.Text, 3)' },
  { name: 'InStr', detail: 'Find text: InStr(This.Text, "x")' },
  { name: 'Replace', detail: 'Replace text: Replace(This.Text, "a", "b")' },
  { name: 'CInt', detail: 'To a whole number: CInt(This.Text)' },
  { name: 'CLng', detail: 'To a long number: CLng(This.Text)' },
  { name: 'CDbl', detail: 'To a decimal: CDbl(This.Text)' },
  { name: 'CStr', detail: 'To text: CStr(123)' },
  { name: 'CBool', detail: 'To true/false: CBool(This.Text)' },
  { name: 'CDate', detail: 'To a date: CDate(This.Text)' },
  { name: 'Abs', detail: 'Absolute value: Abs(-5)' },
  { name: 'Round', detail: 'Round: Round(3.567, 2)' },
  { name: 'IsNumeric', detail: 'Is it a number? IsNumeric(This.Text)' },
  { name: 'SaveRecord', detail: 'Save a record: SaveRecord @sale' },
]

/** Properties every component has in VB6 (Button1.Text, This.Visible …). */
export const COMPONENT_MEMBERS: { name: string; detail: string }[] = [
  { name: 'Text', detail: 'The text on it' },
  { name: 'Caption', detail: 'The label on it' },
  { name: 'Visible', detail: 'True to show it, False to hide it' },
  { name: 'Enabled', detail: 'True to tap it, False to grey it out' },
  { name: 'BackColor', detail: 'Background colour, e.g. "#007aff"' },
  { name: 'ForeColor', detail: 'Text colour' },
  { name: 'BorderColor', detail: 'Border colour' },
  { name: 'FontSize', detail: 'Text size' },
  { name: 'Width', detail: 'Width in pixels' },
  { name: 'Height', detail: 'Height in pixels' },
  { name: 'Left', detail: 'X position' },
  { name: 'Top', detail: 'Y position' },
  { name: 'Name', detail: 'Its name, e.g. Button1' },
]

/** Snippets: a short word that expands to a whole block, VB6-style. */
export const VB_SNIPPETS: { trigger: string; label: string; insert: string; detail: string }[] = [
  {
    trigger: 'if',
    label: 'If … Then … End If',
    insert: 'If  Then\n  \nEnd If',
    detail: 'If a condition is true, run the lines inside',
  },
  {
    trigger: 'for',
    label: 'For … To … Next',
    insert: 'For i = 1 To 10\n  \nNext',
    detail: 'Repeat a set number of times',
  },
  {
    trigger: 'while',
    label: 'While … Wend',
    insert: 'While \n  \nWend',
    detail: 'Repeat while a condition is true',
  },
  {
    trigger: 'do',
    label: 'Do … Loop',
    insert: 'Do\n  \nLoop',
    detail: 'Repeat until Loop While / Until',
  },
  {
    trigger: 'select',
    label: 'Select Case … End Select',
    insert: 'Select Case \n  Case \n  Case Else\nEnd Select',
    detail: 'Pick one of several values',
  },
  {
    trigger: 'dim',
    label: 'Dim … As …',
    insert: 'Dim  As Integer',
    detail: 'Declare a variable, e.g. Dim Total As Integer',
  },
  {
    trigger: 'const',
    label: 'Const … = …',
    insert: 'Const  = ',
    detail: 'A fixed value, e.g. Const VatRate = 0.2',
  },
]

export interface SuggestContext {
  componentNames: string[]
  pageNames: string[]
}

/**
 * Suggestions for the word being typed. `kind` is 'code' for a normal
 * word, 'member' after a dot (Button1.), 'binding' after "@".
 * Type "Di" and the first suggestion is Dim — that is the whole point.
 */
export function getSuggestions(
  prefix: string,
  kind: 'code' | 'member' | 'binding',
  context: SuggestContext,
): Suggestion[] {
  const lower = prefix.toLowerCase()
  const starts = (word: string) => word.toLowerCase().startsWith(lower)
  const out: Suggestion[] = []

  if (kind === 'member') {
    for (const m of COMPONENT_MEMBERS) {
      if (lower === '' || starts(m.name)) out.push({ label: m.name, insert: m.name, detail: m.detail })
    }
    return out.slice(0, 12)
  }

  if (kind === 'binding') {
    for (const root of ['@sale', '@tenant', '@credential']) {
      if (starts(root)) out.push({ label: root, insert: root, detail: 'Data link — pick a field after the dot' })
    }
    return out
  }

  // Snippets first when the trigger matches exactly what was typed.
  for (const s of VB_SNIPPETS) {
    if (starts(s.trigger)) out.push({ label: s.label, insert: s.insert, detail: s.detail })
  }
  for (const kw of VB_KEYWORDS) {
    if (starts(kw) && !out.some((s) => s.label === kw)) {
      out.push({ label: kw, insert: kw, detail: kw === 'Dim' ? 'Declare a variable, e.g. Dim Total As Integer' : 'VB6 keyword' })
    }
  }
  for (const t of VB_TYPES) {
    if (starts(t)) out.push({ label: t, insert: t, detail: 'VB6 type' })
  }
  for (const b of VB_BUILTINS) {
    if (starts(b.name)) out.push({ label: b.name, insert: b.name, detail: b.detail })
  }
  for (const name of context.componentNames) {
    if (starts(name)) out.push({ label: name, insert: name, detail: 'Component on this page' })
  }
  for (const name of context.pageNames) {
    if (starts(name)) out.push({ label: `"${name}"`, insert: `"${name}"`, detail: 'Page — use with ShowPage' })
  }
  // "Di" must offer Dim before anything else.
  out.sort((a, b) => {
    const aExact = a.label.toLowerCase() === lower ? 0 : 1
    const bExact = b.label.toLowerCase() === lower ? 0 : 1
    return aExact - bExact
  })
  return out.slice(0, 12)
}

/** The closing line VB6 adds when you press Enter after an opener, or null. */
export function autoCloseForLine(line: string): string | null {
  const text = line.replace(/'.*$/, '').trim()
  if (/^If\b.*\bThen\s*$/i.test(text)) return 'End If'
  if (/^ElseIf\b.*\bThen\s*$/i.test(text)) return null
  if (/^For\b.+\bTo\b/i.test(text)) return 'Next'
  if (/^While\b/i.test(text)) return 'Wend'
  if (/^Do\b/i.test(text)) return 'Loop'
  if (/^Select\s+Case\b/i.test(text)) return 'End Select'
  if (/^Sub\b/i.test(text)) return 'End Sub'
  if (/^Function\b/i.test(text)) return 'End Function'
  if (/^With\b/i.test(text)) return 'End With'
  return null
}

/** True when this line opens a block, so the next line is indented one step. */
export function opensBlock(line: string): boolean {
  return autoCloseForLine(line) !== null
    || /^(ElseIf\b.*\bThen|Else|Case\b|Case\s+Else)\s*$/i.test(line.replace(/'.*$/, '').trim())
}

/** Leading spaces of a line. */
export function indentOf(line: string): string {
  return line.match(/^ */)?.[0] ?? ''
}

export type TokenClass = 'keyword' | 'string' | 'comment' | 'number' | 'binding' | 'type' | 'plain'

export interface Token {
  text: string
  cls: TokenClass
}

const KEYWORD_SET = new Set(VB_KEYWORDS.map((k) => k.toLowerCase()))
const TYPE_SET = new Set(VB_TYPES.map((t) => t.toLowerCase()))

/** Split one line into coloured tokens for the highlight layer. */
export function highlightLine(line: string): Token[] {
  const tokens: Token[] = []
  let i = 0
  const push = (text: string, cls: TokenClass) => {
    if (text === '') return
    const last = tokens[tokens.length - 1]
    if (last && last.cls === cls) last.text += text
    else tokens.push({ text, cls })
  }
  while (i < line.length) {
    const ch = line[i]
    if (ch === "'") {
      push(line.slice(i), 'comment')
      break
    }
    if (ch === '"') {
      const end = line.indexOf('"', i + 1)
      const stop = end === -1 ? line.length : end + 1
      push(line.slice(i, stop), 'string')
      i = stop
      continue
    }
    if (ch === '@') {
      const m = line.slice(i).match(/^@[A-Za-z_][A-Za-z0-9_.]*/)
      if (m) {
        push(m[0], 'binding')
        i += m[0].length
        continue
      }
    }
    if (/[0-9]/.test(ch)) {
      const m = line.slice(i).match(/^[0-9]+(\.[0-9]+)?/)
      if (m) {
        push(m[0], 'number')
        i += m[0].length
        continue
      }
    }
    if (/[A-Za-z_]/.test(ch)) {
      const m = line.slice(i).match(/^[A-Za-z_][A-Za-z0-9_]*/)
      if (m) {
        const word = m[0]
        const lower = word.toLowerCase()
        // "End If" is one keyword: colour both words together.
        if (lower === 'end') {
          const rest = line.slice(i + word.length).match(/^\s+(If|Sub|Function|Select|With)\b/i)
          if (rest) {
            push(word + rest[0], 'keyword')
            i += word.length + rest[0].length
            continue
          }
        }
        if (KEYWORD_SET.has(lower)) push(word, 'keyword')
        else if (TYPE_SET.has(lower)) push(word, 'type')
        else push(word, 'plain')
        i += word.length
        continue
      }
    }
    push(ch, 'plain')
    i++
  }
  return tokens
}
