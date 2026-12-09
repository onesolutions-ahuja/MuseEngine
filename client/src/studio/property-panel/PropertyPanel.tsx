import type { StudioComponent } from '../design-model'
import './property-panel.css'

export interface PropertyPanelProps {
  /** The selected component, or null when nothing is selected. */
  component: StudioComponent | null
  /** Called with the updated component on every edit. */
  onChange: (updated: StudioComponent) => void
}

function isHexColour(value: string): boolean {
  return /^#[0-9a-fA-F]{6}$/.test(value)
}

interface NumberFieldProps {
  label: string
  value: number
  onChange: (value: number) => void
}

function NumberField({ label, value, onChange }: NumberFieldProps) {
  return (
    <label className="pp-field">
      <span className="pp-label">{label}</span>
      <input
        type="number"
        className="pp-input"
        value={value}
        onChange={(e) => {
          const next = Number(e.target.value)
          if (!Number.isNaN(next)) onChange(next)
        }}
      />
    </label>
  )
}

interface ColourFieldProps {
  label: string
  value: string
  onChange: (value: string) => void
}

function ColourField({ label, value, onChange }: ColourFieldProps) {
  return (
    <label className="pp-field">
      <span className="pp-label">{label}</span>
      <span className="pp-colour-row">
        <input
          type="text"
          className="pp-input pp-colour-text"
          value={value}
          placeholder="transparent"
          onChange={(e) => onChange(e.target.value)}
        />
        {isHexColour(value) ? (
          <input
            type="color"
            className="pp-colour-swatch"
            value={value}
            onChange={(e) => onChange(e.target.value)}
            aria-label={`${label} colour picker`}
          />
        ) : null}
      </span>
    </label>
  )
}

interface SelectFieldProps {
  label: string
  value: string
  options: readonly string[]
  onChange: (value: string) => void
}

function SelectField({ label, value, options, onChange }: SelectFieldProps) {
  return (
    <label className="pp-field">
      <span className="pp-label">{label}</span>
      <select
        className="pp-input"
        value={value}
        onChange={(e) => onChange(e.target.value)}
      >
        {options.map((option) => (
          <option key={option} value={option}>
            {option}
          </option>
        ))}
      </select>
    </label>
  )
}

/**
 * Property panel for the selected component: edit X, Y, width, height,
 * colour, border, shadow and font by hand. Every edit updates the
 * component object through onChange — nothing is saved here.
 */
export function PropertyPanel({ component, onChange }: PropertyPanelProps) {
  if (!component) {
    return (
      <aside className="pp-panel">
        <h2 className="pp-title">Properties</h2>
        <p className="pp-empty">Select a component to edit its properties.</p>
      </aside>
    )
  }

  const set = (patch: Partial<StudioComponent>) => onChange({ ...component, ...patch })
  const setStyle = (patch: Partial<StudioComponent['style']>) =>
    onChange({ ...component, style: { ...component.style, ...patch } })
  const setProp = (name: string, value: string) =>
    onChange({ ...component, props: { ...component.props, [name]: value } })

  const textPropName =
    component.type === 'button' || component.type === 'menuitem'
      ? 'label'
      : component.type === 'text'
        ? 'text'
        : component.type === 'input'
          ? 'placeholder'
          : null
  const textValue =
    textPropName !== null
      ? (component.bindings[textPropName] ??
        (typeof component.props[textPropName] === 'string' ? component.props[textPropName] : ''))
      : null

  return (
    <aside className="pp-panel">
      <h2 className="pp-title">Properties</h2>
      <p className="pp-subtitle">
        {component.type} · {component.name}
      </p>

      <label className="pp-field">
        <span className="pp-label">Name</span>
        <input
          type="text"
          className="pp-input"
          value={component.name}
          onChange={(e) => set({ name: e.target.value })}
        />
      </label>

      {textPropName !== null && textValue !== null ? (
        <label className="pp-field">
          <span className="pp-label">{textPropName === 'label' ? 'Label' : textPropName === 'text' ? 'Text' : 'Placeholder'}</span>
          <input
            type="text"
            className="pp-input"
            value={textValue}
            disabled={component.bindings[textPropName] !== undefined}
            title={
              component.bindings[textPropName] !== undefined
                ? `Bound to ${component.bindings[textPropName]} — edit the binding to change it`
                : undefined
            }
            onChange={(e) => setProp(textPropName, e.target.value)}
          />
        </label>
      ) : null}

      <h3 className="pp-section">Position &amp; size</h3>
      <div className="pp-grid">
        <NumberField label="X" value={component.x} onChange={(x) => set({ x })} />
        <NumberField label="Y" value={component.y} onChange={(y) => set({ y })} />
        <NumberField label="Width" value={component.width} onChange={(width) => set({ width })} />
        <NumberField label="Height" value={component.height} onChange={(height) => set({ height })} />
      </div>

      <h3 className="pp-section">Text</h3>
      <ColourField label="Colour" value={component.style.color} onChange={(color) => setStyle({ color })} />
      <div className="pp-grid">
        <NumberField label="Font size" value={component.style.fontSize} onChange={(fontSize) => setStyle({ fontSize })} />
        <SelectField
          label="Font weight"
          value={component.style.fontWeight}
          options={['300', '400', '500', '600', '700', '800']}
          onChange={(fontWeight) => setStyle({ fontWeight })}
        />
      </div>
      <SelectField
        label="Text alignment"
        value={component.style.textAlign}
        options={['left', 'center', 'right']}
        onChange={(textAlign) => setStyle({ textAlign: textAlign as 'left' | 'center' | 'right' })}
      />

      <h3 className="pp-section">Border</h3>
      <ColourField label="Border colour" value={component.style.borderColor} onChange={(borderColor) => setStyle({ borderColor })} />
      <div className="pp-grid">
        <NumberField label="Border width" value={component.style.borderWidth} onChange={(borderWidth) => setStyle({ borderWidth })} />
        <NumberField label="Corner radius" value={component.style.borderRadius} onChange={(borderRadius) => setStyle({ borderRadius })} />
      </div>

      <h3 className="pp-section">Background &amp; shadow</h3>
      <ColourField label="Background" value={component.style.backgroundColor} onChange={(backgroundColor) => setStyle({ backgroundColor })} />
      <label className="pp-field">
        <span className="pp-label">Shadow</span>
        <input
          type="text"
          className="pp-input"
          value={component.style.shadow}
          placeholder="none"
          onChange={(e) => setStyle({ shadow: e.target.value })}
        />
      </label>
      <button type="button" className="pp-clear-shadow" onClick={() => setStyle({ shadow: 'none' })}>
        No shadow
      </button>
      <div className="pp-grid">
        <NumberField label="Padding" value={component.style.padding} onChange={(padding) => setStyle({ padding })} />
      </div>
    </aside>
  )
}
