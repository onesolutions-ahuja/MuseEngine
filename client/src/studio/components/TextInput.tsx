import { displayText } from './style'
import type { LeafProps } from './Button'

/** A line of text. Content comes from props.text, or a @ binding on `text`. */
export function StudioText({ component }: LeafProps) {
  const text = displayText(component, 'text', component.name)
  return <span className="studio-text">{text}</span>
}

/** A text input. Placeholder / value come from props, or a @ binding. */
export function StudioInput({ component }: LeafProps) {
  const placeholder = displayText(component, 'placeholder', '')
  const value = displayText(component, 'value', '')
  const label = component.bindings['label'] ?? (typeof component.props['label'] === 'string' ? component.props['label'] : '')
  return (
    <label className="studio-input-wrap">
      {label ? <span className="studio-input-label">{label}</span> : null}
      <input
        type="text"
        className="studio-input"
        placeholder={placeholder || undefined}
        defaultValue={value || undefined}
        readOnly
        onClick={(e) => e.stopPropagation()}
      />
    </label>
  )
}
