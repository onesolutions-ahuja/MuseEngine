// Plain textarea code editor with line numbers, red-marked problem
// lines, VB6 syntax colours, IntelliSense and auto-close.
// No new dependencies. The visible text is a <pre> under a transparent
// textarea, so problem lines can be tinted red while typing stays native
// (caret, selection, undo, paste all work as a normal textarea).
//
// VB6 IDE behaviour, as in VB6 itself:
// - Type a few letters ("Di") and a list appears near the caret with
//   the matching word ("Dim"). Tab or Enter takes it, Esc closes it,
//   Up/Down moves in it. After a dot ("Button1.") it offers the
//   component's properties (Text, Visible …). After "@" it offers
//   @sale, @tenant, @credential.
// - Press Enter after "If … Then" and the editor adds "End If" below
//   and puts the caret on the empty line between them. Same for
//   For/Next, While/Wend, Do/Loop, Select Case/End Select,
//   Sub/End Sub, Function/End Function, With/End With.
// - Keywords are blue, strings red, comments green, numbers and
//   @ links purple, types teal — the VB6 colours.

import { useEffect, useRef, useState } from 'react'
import type { LocalProblem } from './diagnostics'
import {
  autoCloseForLine,
  getSuggestions,
  highlightLine,
  indentOf,
  opensBlock,
  type Suggestion,
} from './vb6'

interface CodeEditorProps {
  value: string
  onChange: (value: string) => void
  problems: LocalProblem[]
  placeholder?: string
  readOnly?: boolean
  label: string
  /** { line, nonce } — when nonce changes, move the caret to that line. */
  focusRequest?: { line: number; nonce: number } | null
  /** Names the IntelliSense list can offer. */
  componentNames?: string[]
  pageNames?: string[]
}

const LINE_HEIGHT = 20
const CHAR_WIDTH = 7.2

export function CodeEditor({ value, onChange, problems, placeholder, readOnly, label, focusRequest, componentNames = [], pageNames = [] }: CodeEditorProps) {
  const textRef = useRef<HTMLTextAreaElement>(null)
  const preRef = useRef<HTMLPreElement>(null)
  const gutterRef = useRef<HTMLDivElement>(null)
  const [suggestions, setSuggestions] = useState<Suggestion[]>([])
  const [suggestIndex, setSuggestIndex] = useState(0)
  const [suggestPos, setSuggestPos] = useState<{ top: number; left: number } | null>(null)
  const [pendingCaret, setPendingCaret] = useState<number | null>(null)

  useEffect(() => {
    if (pendingCaret === null || !textRef.current) return
    const ta = textRef.current
    ta.focus()
    ta.setSelectionRange(pendingCaret, pendingCaret)
    setPendingCaret(null)
  }, [pendingCaret, value])

  useEffect(() => {
    if (!focusRequest || !textRef.current) return
    const ta = textRef.current
    const lines = value.split('\n')
    const lineIdx = Math.min(Math.max(focusRequest.line - 1, 0), lines.length - 1)
    let pos = 0
    for (let i = 0; i < lineIdx; i++) pos += lines[i].length + 1
    ta.focus()
    ta.setSelectionRange(pos, pos + lines[lineIdx].length)
  }, [focusRequest, value])

  const badLines = new Set(problems.map((p) => p.line))
  const lines = value.split('\n')
  // Keep the trailing line visible when the code ends with a newline.
  const displayLines = value === '' ? [''] : lines

  const syncScroll = () => {
    const ta = textRef.current
    if (!ta) return
    if (preRef.current) {
      preRef.current.scrollTop = ta.scrollTop
      preRef.current.scrollLeft = ta.scrollLeft
    }
    if (gutterRef.current) gutterRef.current.scrollTop = ta.scrollTop
  }

  /** Work out what the user is typing right now, and offer matches. */
  const updateSuggestions = (text: string, caret: number) => {
    const ta = textRef.current
    if (!ta) {
      setSuggestions([])
      return
    }
    const before = text.slice(0, caret)
    const lineStart = before.lastIndexOf('\n') + 1
    const lineText = before.slice(lineStart)
    // Inside a string or a comment: VB6 shows no list there.
    const quoteCount = (lineText.match(/"/g) ?? []).length
    if (lineText.includes("'") || quoteCount % 2 !== 0) {
      setSuggestions([])
      return
    }
    let kind: 'code' | 'member' | 'binding' = 'code'
    let prefix = ''
    const member = lineText.match(/([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_]*)$/)
    const binding = lineText.match(/@([A-Za-z_]*)$/)
    const word = lineText.match(/([A-Za-z_][A-Za-z0-9_]*)$/)
    if (member) {
      kind = 'member'
      prefix = member[2]
    } else if (binding) {
      kind = 'binding'
      prefix = '@' + binding[1]
    } else if (word) {
      prefix = word[1]
    }
    if (prefix.length < 1) {
      setSuggestions([])
      return
    }
    const list = getSuggestions(prefix, kind, { componentNames, pageNames })
    if (list.length === 0) {
      setSuggestions([])
      return
    }
    const lineIdx = before.split('\n').length - 1
    const col = caret - lineStart
    setSuggestions(list)
    setSuggestIndex(0)
    setSuggestPos({
      top: 10 + (lineIdx + 1) * LINE_HEIGHT - ta.scrollTop,
      left: 12 + Math.min(col, 60) * CHAR_WIDTH - ta.scrollLeft,
    })
  }

  const acceptSuggestion = (s: Suggestion) => {
    const ta = textRef.current
    if (!ta) return
    const caret = ta.selectionStart
    const before = value.slice(0, caret)
    const after = value.slice(caret)
    const lineStart = before.lastIndexOf('\n') + 1
    const lineText = before.slice(lineStart)
    const member = lineText.match(/([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_]*)$/)
    const binding = lineText.match(/@([A-Za-z_]*)$/)
    const word = lineText.match(/([A-Za-z_][A-Za-z0-9_]*)$/)
    let replaceLen = 0
    if (member) replaceLen = member[2].length
    else if (binding) replaceLen = binding[1].length + 1
    else if (word) replaceLen = word[1].length
    const insert = s.insert
    const next = before.slice(0, caret - replaceLen) + insert + after
    // A snippet such as "If … Then … End If" puts the caret inside it.
    const caretInInsert = insert.indexOf('  \n')
    onChange(next)
    setSuggestions([])
    setPendingCaret(caret - replaceLen + (caretInInsert >= 0 ? caretInInsert + 2 : insert.length))
  }

  const handleChange = (next: string) => {
    onChange(next)
    const ta = textRef.current
    if (ta) updateSuggestions(next, ta.selectionStart)
  }

  const handleKeyDown = (e: React.KeyboardEvent<HTMLTextAreaElement>) => {
    const ta = e.currentTarget
    if (suggestions.length > 0) {
      if (e.key === 'ArrowDown') {
        e.preventDefault()
        setSuggestIndex((i) => Math.min(i + 1, suggestions.length - 1))
        return
      }
      if (e.key === 'ArrowUp') {
        e.preventDefault()
        setSuggestIndex((i) => Math.max(i - 1, 0))
        return
      }
      if (e.key === 'Escape') {
        e.preventDefault()
        setSuggestions([])
        return
      }
      if (e.key === 'Tab' || e.key === 'Enter') {
        e.preventDefault()
        acceptSuggestion(suggestions[suggestIndex])
        return
      }
    }
    if (e.key === 'Tab') {
      e.preventDefault()
      const start = ta.selectionStart
      const end = ta.selectionEnd
      onChange(value.slice(0, start) + '  ' + value.slice(end))
      setPendingCaret(start + 2)
      return
    }
    if (e.key === 'Enter') {
      e.preventDefault()
      const caret = ta.selectionStart
      const before = value.slice(0, caret)
      const after = value.slice(caret)
      const lineStart = before.lastIndexOf('\n') + 1
      const lineText = before.slice(lineStart)
      const indent = indentOf(lineText)
      const closer = autoCloseForLine(lineText)
      const step = opensBlock(lineText) ? '  ' : ''
      if (closer) {
        // If … Then  ->  If … Then / (caret) / End If, at the same indent.
        const next = `${before}\n${indent}${step}\n${indent}${closer}${after}`
        onChange(next)
        setPendingCaret(before.length + 1 + indent.length + step.length)
        setSuggestions([])
      } else {
        const next = `${before}\n${indent}${step}${after}`
        onChange(next)
        setPendingCaret(before.length + 1 + indent.length + step.length)
        setSuggestions([])
      }
    }
  }

  return (
    <div className="ce-editor" aria-label={label}>
      <div className="ce-gutter" ref={gutterRef} aria-hidden="true">
        {displayLines.map((_, i) => (
          <div key={i} className={badLines.has(i + 1) ? 'ce-line-no ce-line-no-bad' : 'ce-line-no'}>
            {i + 1}
          </div>
        ))}
      </div>
      <div className="ce-body">
        <pre className="ce-highlight" ref={preRef} aria-hidden="true">
          {displayLines.map((line, i) => (
            <div key={i} className={badLines.has(i + 1) ? 'ce-code-line ce-code-line-bad' : 'ce-code-line'}>
              {line === '' ? (
                '\u00a0'
              ) : (
                highlightLine(line).map((token, j) => (
                  <span key={j} className={`ce-tok ce-tok-${token.cls}`}>
                    {token.text}
                  </span>
                ))
              )}
            </div>
          ))}
          {'\n'}
        </pre>
        <textarea
          ref={textRef}
          className="ce-textarea"
          value={value}
          onChange={(e) => handleChange(e.target.value)}
          onKeyDown={handleKeyDown}
          onScroll={syncScroll}
          onBlur={() => {
            // Let a tap on a suggestion land before the list closes.
            setTimeout(() => setSuggestions([]), 150)
          }}
          placeholder={placeholder}
          readOnly={readOnly}
          spellCheck={false}
          autoCapitalize="off"
          autoCorrect="off"
          wrap="off"
          aria-label={label}
        />
        {suggestions.length > 0 && suggestPos && (
          <div
            className="ce-suggest"
            style={{ top: suggestPos.top, left: Math.min(suggestPos.left, 320) }}
            role="listbox"
            aria-label="Suggestions — Tab or Enter to take one"
          >
            {suggestions.map((s, i) => (
              <button
                key={s.label + i}
                type="button"
                role="option"
                aria-selected={i === suggestIndex}
                className={i === suggestIndex ? 'ce-suggest-item ce-suggest-item-active' : 'ce-suggest-item'}
                onMouseDown={(e) => {
                  e.preventDefault()
                  acceptSuggestion(s)
                }}
                onMouseEnter={() => setSuggestIndex(i)}
              >
                <span className="ce-suggest-label">{s.label}</span>
                <span className="ce-suggest-detail">{s.detail}</span>
              </button>
            ))}
          </div>
        )}
      </div>
    </div>
  )
}
