// Plain textarea code editor with line numbers and red-marked problem lines.
// No new dependencies. The visible text is a <pre> under a transparent
// textarea, so problem lines can be tinted red while typing stays native
// (caret, selection, undo, paste all work as a normal textarea).

import { useEffect, useRef } from 'react'
import type { LocalProblem } from './diagnostics'

interface CodeEditorProps {
  value: string
  onChange: (value: string) => void
  problems: LocalProblem[]
  placeholder?: string
  readOnly?: boolean
  label: string
  /** { line, nonce } — when nonce changes, move the caret to that line. */
  focusRequest?: { line: number; nonce: number } | null
}

export function CodeEditor({ value, onChange, problems, placeholder, readOnly, label, focusRequest }: CodeEditorProps) {
  const textRef = useRef<HTMLTextAreaElement>(null)
  const preRef = useRef<HTMLPreElement>(null)
  const gutterRef = useRef<HTMLDivElement>(null)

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
              {line === '' ? '\u00a0' : line}
            </div>
          ))}
          {'\n'}
        </pre>
        <textarea
          ref={textRef}
          className="ce-textarea"
          value={value}
          onChange={(e) => onChange(e.target.value)}
          onScroll={syncScroll}
          placeholder={placeholder}
          readOnly={readOnly}
          spellCheck={false}
          autoCapitalize="off"
          autoCorrect="off"
          wrap="off"
          aria-label={label}
        />
      </div>
    </div>
  )
}
