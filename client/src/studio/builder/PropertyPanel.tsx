// Property panel: edit the selected component — position (X/Y),
// size, style, props, a @ data binding, and VB6-style event code.
// Every field writes back into the design model; nothing here calls
// an API. The coding module (another agent) owns the code editor;
// this panel only holds the small per-event code fields.
import type { ComponentStyle, StudioComponent, StudioPage } from '../design-model'
import { isBinding } from '../design-model'
import { paletteItem } from './palette'

interface Props {
  comp: StudioComponent | null
  page: StudioPage
  pages: StudioPage[]
  onChange: (patch: Partial<StudioComponent>) => void
  onStyleChange: (patch: Partial<ComponentStyle>) => void
  onDelete: () => void
}

const NAMED_COLOURS: Record<string, string> = {
  blue: '#007aff', red: '#ff3b30', green: '#34c759', black: '#111111',
  white: '#ffffff', grey: '#8e8e93', gray: '#8e8e93', yellow: '#ffcc00',
  orange: '#ff9500', purple: '#af52de',
}

const COLOUR_PRESETS = ['#ffffff', '#111111', '#007aff', '#34c759', '#ff3b30', '#ffcc00', '#ff9500', '#f5f5f7']

/** A hex colour the native picker can show, or '' when the value is not a hex colour. */
function toHex(value: string): string {
  const v = value.trim().toLowerCase()
  if (/^#[0-9a-f]{6}$/.test(v)) return v
  if (/^#[0-9a-f]{3}$/.test(v)) return `#${v[1]}${v[1]}${v[2]}${v[2]}${v[3]}${v[3]}`
  return NAMED_COLOURS[v] ?? ''
}

/** Colour field: native picker + typeable value + presets + Transparent. No more typing "transparent". */
function ColourField({ label, value, onChange }: { label: string; value: string; onChange: (v: string) => void }) {
  const isTransparent = value.trim().toLowerCase() === 'transparent' || value.trim() === ''
  const hex = toHex(value)
  return (
    <label>
      {label}
      <span className="colour-field">
        <input
          type="color"
          value={hex || '#ffffff'}
          aria-label={`${label} colour picker`}
          onChange={(e) => onChange(e.target.value)}
        />
        <input
          type="text"
          value={value}
          placeholder="transparent"
          onChange={(e) => onChange(e.target.value)}
          aria-label={`${label} colour value`}
        />
      </span>
      <span className="colour-swatches">
        <button
          type="button"
          className="colour-transparent"
          aria-pressed={isTransparent}
          title="Transparent — no colour"
          onClick={() => onChange('transparent')}
        >
          Transparent
        </button>
        {COLOUR_PRESETS.map((c) => (
          <button
            key={c}
            type="button"
            className="colour-swatch"
            style={{ backgroundColor: c }}
            aria-pressed={!isTransparent && hex === c}
            title={c}
            aria-label={`Use ${c}`}
            onClick={() => onChange(c)}
          />
        ))}
      </span>
    </label>
  )
}

export default function PropertyPanel({ comp, page, pages, onChange, onStyleChange, onDelete }: Props) {
  if (!comp) {
    return (
      <aside className="panel props-panel">
        <h2>Properties</h2>
        <p className="muted small">Click a component on the canvas to edit it here.</p>
        <p className="hint">Drag components from the palette. Drag a component onto a container to put it inside.</p>
      </aside>
    )
  }

  const info = paletteItem(comp.type)
  const parent = comp.parentId ? page.components.find((c) => c.id === comp.parentId) : null
  const binding = comp.bindings.text ?? ''
  const bindingOk = binding === '' || isBinding(binding)

  function num(value: string, fallback: number): number {
    const n = Number(value)
    return Number.isFinite(n) ? n : fallback
  }

  return (
    <aside className="panel props-panel">
      <h2>Properties</h2>
      <p className="small muted">
        {info.label} · {parent ? `inside ${parent.name}` : 'on page'}
      </p>

      <label>
        Name
        <input value={comp.name} onChange={(e) => onChange({ name: e.target.value })} />
      </label>

      <div className="prop-grid">
        <label>
          X
          <input
            type="number"
            value={comp.x}
            onChange={(e) => onChange({ x: num(e.target.value, comp.x) })}
          />
        </label>
        <label>
          Y
          <input
            type="number"
            value={comp.y}
            onChange={(e) => onChange({ y: num(e.target.value, comp.y) })}
          />
        </label>
        <label>
          Width
          <input
            type="number"
            value={comp.width}
            onChange={(e) => onChange({ width: Math.max(24, num(e.target.value, comp.width)) })}
          />
        </label>
        <label>
          Height
          <input
            type="number"
            value={comp.height}
            onChange={(e) => onChange({ height: Math.max(24, num(e.target.value, comp.height)) })}
          />
        </label>
      </div>

      <h3>Style</h3>
      <div className="prop-grid">
        <ColourField label="Background" value={comp.style.backgroundColor} onChange={(v) => onStyleChange({ backgroundColor: v })} />
        <ColourField label="Text colour" value={comp.style.color} onChange={(v) => onStyleChange({ color: v })} />
        <ColourField label="Border colour" value={comp.style.borderColor} onChange={(v) => onStyleChange({ borderColor: v })} />
        <label>
          Border width
          <input
            type="number"
            value={comp.style.borderWidth}
            onChange={(e) => onStyleChange({ borderWidth: Math.max(0, num(e.target.value, 0)) })}
          />
        </label>
        <label>
          Corner radius
          <input
            type="number"
            value={comp.style.borderRadius}
            onChange={(e) => onStyleChange({ borderRadius: Math.max(0, num(e.target.value, 0)) })}
          />
        </label>
        <label>
          Font size
          <input
            type="number"
            value={comp.style.fontSize}
            onChange={(e) => onStyleChange({ fontSize: Math.max(8, num(e.target.value, 14)) })}
          />
        </label>
        <label>
          Font weight
          <select value={comp.style.fontWeight} onChange={(e) => onStyleChange({ fontWeight: e.target.value })}>
            <option value="400">Regular</option>
            <option value="600">Semi-bold</option>
            <option value="700">Bold</option>
          </select>
        </label>
        <label>
          Padding
          <input
            type="number"
            value={comp.style.padding}
            onChange={(e) => onStyleChange({ padding: Math.max(0, num(e.target.value, 0)) })}
          />
        </label>
        <label>
          Align
          <select
            value={comp.style.textAlign}
            onChange={(e) =>
              onStyleChange({ textAlign: e.target.value as ComponentStyle['textAlign'] })
            }
          >
            <option value="left">Left</option>
            <option value="center">Centre</option>
            <option value="right">Right</option>
          </select>
        </label>
        <label>
          Shadow
          <select value={comp.style.shadow} onChange={(e) => onStyleChange({ shadow: e.target.value })}>
            <option value="none">None</option>
            <option value="0 1px 3px rgba(0,0,0,0.12)">Small</option>
            <option value="0 4px 12px rgba(0,0,0,0.15)">Medium</option>
            <option value="0 8px 24px rgba(0,0,0,0.18)">Large</option>
          </select>
        </label>
      </div>

      <h3>Content</h3>
      {(comp.type === 'button' || comp.type === 'menuitem' || comp.type === 'text') && (
        <label>
          Label
          <input
            value={String(comp.props.label ?? comp.props.text ?? '')}
            onChange={(e) =>
              onChange({
                props: {
                  ...comp.props,
                  ...(comp.type === 'text' ? { text: e.target.value } : { label: e.target.value }),
                },
              })
            }
          />
        </label>
      )}
      {comp.type === 'input' && (
        <label>
          Placeholder
          <input
            value={String(comp.props.placeholder ?? '')}
            onChange={(e) => onChange({ props: { ...comp.props, placeholder: e.target.value } })}
          />
        </label>
      )}
      {comp.type === 'image' && (
        <label>
          Image — assets URL or @field
          <input
            value={String(comp.props.src ?? '')}
            onChange={(e) => onChange({ props: { ...comp.props, src: e.target.value } })}
          />
        </label>
      )}
      {comp.type === 'menuitem' && (
        <label>
          Goes to page
          <select
            value={String(comp.props.targetPage ?? '')}
            onChange={(e) => onChange({ props: { ...comp.props, targetPage: e.target.value } })}
          >
            <option value="">— none —</option>
            {pages.map((p) => (
              <option key={p.id} value={p.name}>
                {p.name}
              </option>
            ))}
          </select>
        </label>
      )}
      {(comp.type === 'list' || comp.type === 'table') && (
        <label>
          Data binding
          <input
            value={String(comp.props.binding ?? '')}
            onChange={(e) => onChange({ props: { ...comp.props, binding: e.target.value } })}
            placeholder="@sale.items"
          />
        </label>
      )}

      {(comp.type === 'button' || comp.type === 'text') && (
        <label>
          Bind text to @field
          <input
            value={binding}
            onChange={(e) => onChange({ bindings: { ...comp.bindings, text: e.target.value } })}
            placeholder="@sale.item.categoryname"
          />
          {!bindingOk && <span className="error small">Use @object.field, no spaces.</span>}
        </label>
      )}

      <h3>Events — VB6-style code</h3>
      <label>
        OnClick
        <textarea
          rows={2}
          value={comp.events.OnClick ?? ''}
          onChange={(e) => onChange({ events: { ...comp.events, OnClick: e.target.value } })}
          placeholder="e.g. OpenPage(&quot;Checkout&quot;)"
        />
      </label>
      <label>
        OnLoad
        <textarea
          rows={2}
          value={comp.events.OnLoad ?? ''}
          onChange={(e) => onChange({ events: { ...comp.events, OnLoad: e.target.value } })}
          placeholder="Code that runs when the page loads"
        />
      </label>

      <button className="btn btn-danger btn-block" onClick={onDelete}>
        Delete component
      </button>
      <p className="hint">Deleting this component also deletes its code — the code lives on the component, so there is nothing left behind.</p>
    </aside>
  )
}
