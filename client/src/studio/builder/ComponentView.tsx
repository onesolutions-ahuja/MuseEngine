// One component on the canvas, rendered from the design model.
// Handles pointer drag to move, the corner handle to resize, click to
// select, and — in preview mode — menu-item clicks that navigate
// between pages. Nested components render inside their parent.
//
// DESIGN = PREVIEW: this file must render a component with exactly the
// same box and visual style as Preview does. Both use
// componentBoxStyle + componentVisualStyle from ../components/style,
// and the same leaf components (StudioButton/Text/Input/List/Table/
// Image/MenuBar). The old code had its own .cv-button CSS that forced
// every button blue in Design, while Preview used the component's own
// (transparent) style — so Design showed a big blue button and Preview
// showed plain black text. That is fixed here: if Design and Preview
// ever disagree again, it is a bug in this file or in style.ts.
import { useRef } from 'react'
import type { RefObject } from 'react'
import type { StudioComponent, StudioPage } from '../design-model'
import { componentBoxStyle, componentVisualStyle } from '../components/style'
import { StudioButton } from '../components/Button'
import { StudioInput, StudioText } from '../components/TextInput'
import { StudioList, StudioTable } from '../components/ListTable'
import { StudioImage } from '../components/ImageBlock'
import { StudioMenuBar } from '../components/MenuBar'
import { paletteItem } from './palette'

interface Props {
  comp: StudioComponent
  components: StudioComponent[]
  page: StudioPage
  pages: StudioPage[]
  scale: number
  selectedId: string | null
  preview: boolean
  /** Ids of components with a diagnostic: broken link or bad formula — red shadow. */
  brokenIds?: Set<string>
  canvasRef: RefObject<HTMLDivElement | null>
  onSelect: (id: string) => void
  /** Double-click opens the code editor for this component. */
  onDoubleClick: (id: string) => void
  onMove: (id: string, x: number, y: number) => void
  onMoveEnd: (id: string, absX: number, absY: number) => void
  onResize: (id: string, width: number, height: number) => void
  onNavigate: (pageId: string) => void
}

export default function ComponentView(props: Props) {
  const { comp, components, scale, preview, canvasRef } = props
  const selected = comp.id === props.selectedId
  const elRef = useRef<HTMLDivElement | null>(null)
  const dragRef = useRef<{
    mode: 'move' | 'resize'
    startClientX: number
    startClientY: number
    startX: number
    startY: number
    startW: number
    startH: number
  } | null>(null)

  const children = components.filter((c) => c.parentId === comp.id)
  const lastClickRef = useRef<{ id: string; time: number } | null>(null)

  function startDrag(e: React.PointerEvent, mode: 'move' | 'resize') {
    if (preview) return
    e.stopPropagation()
    // Do NOT preventDefault here: it swallows the browser's dblclick,
    // so double-clicking a component never opened its code editor.
    props.onSelect(comp.id)
    dragRef.current = {
      mode,
      startClientX: e.clientX,
      startClientY: e.clientY,
      startX: comp.x,
      startY: comp.y,
      startW: comp.width,
      startH: comp.height,
    }
    const onMove = (ev: PointerEvent) => {
      const d = dragRef.current
      if (!d) return
      const dx = (ev.clientX - d.startClientX) / scale
      const dy = (ev.clientY - d.startClientY) / scale
      if (d.mode === 'move') {
        props.onMove(comp.id, Math.max(0, Math.round(d.startX + dx)), Math.max(0, Math.round(d.startY + dy)))
      } else {
        props.onResize(
          comp.id,
          Math.max(24, Math.round(d.startW + dx)),
          Math.max(24, Math.round(d.startH + dy)),
        )
      }
    }
    const onUp = () => {
      const d = dragRef.current
      dragRef.current = null
      window.removeEventListener('pointermove', onMove)
      window.removeEventListener('pointerup', onUp)
      if (d?.mode === 'move' && elRef.current && canvasRef.current) {
        // Absolute page position of the dropped component, so the
        // builder can reparent it into a container it landed in.
        const r = elRef.current.getBoundingClientRect()
        const c = canvasRef.current.getBoundingClientRect()
        props.onMoveEnd(comp.id, (r.left - c.left) / scale, (r.top - c.top) / scale)
      }
    }
    window.addEventListener('pointermove', onMove)
    window.addEventListener('pointerup', onUp)
  }

  function handleClick(e: React.MouseEvent) {
    e.stopPropagation()
    if (preview) {
      if (comp.type === 'menuitem') {
        const target = String(comp.props.targetPage ?? '')
        const page = props.pages.find((p) => p.name === target)
        if (page) props.onNavigate(page.id)
      }
      return
    }
    props.onSelect(comp.id)
    // Fallback double-click detection: the drag handler used to swallow
    // the browser dblclick, so a second click within 350ms opens code too.
    const now = Date.now()
    const last = lastClickRef.current
    if (last && last.id === comp.id && now - last.time < 350) {
      lastClickRef.current = null
      props.onDoubleClick(comp.id)
    } else {
      lastClickRef.current = { id: comp.id, time: now }
    }
  }

  const broken = props.brokenIds?.has(comp.id) ?? false
  // Same box + visual style as Preview (StudioRenderer). Nothing here
  // invents a colour, a background or a size of its own.
  const baseStyle: React.CSSProperties = {
    ...componentBoxStyle(comp),
    ...componentVisualStyle(comp, broken),
    overflow: 'hidden',
  }

  const label = String(comp.props.label ?? comp.props.text ?? comp.name)
  const info = paletteItem(comp.type)
  const leafProps = { component: comp, hasError: broken }

  // Leaf content: the same components Preview uses, so the text, the
  // "No data" list and the image placeholder look identical.
  // Buttons / menu items are spans here (not <button>) so a click
  // selects the component in Design instead of activating it.
  let inner: React.ReactNode
  switch (comp.type) {
    case 'button':
      inner = <StudioButton {...leafProps} />
      break
    case 'text':
      inner = <StudioText {...leafProps} />
      break
    case 'input':
      inner = <StudioInput {...leafProps} />
      break
    case 'list':
      inner = <StudioList {...leafProps} />
      break
    case 'table':
      inner = <StudioTable {...leafProps} />
      break
    case 'image':
      inner = <StudioImage {...leafProps} />
      break
    case 'menubar':
      inner = (
        <StudioMenuBar component={comp} hasError={broken}>
          {children.length === 0 ? <span className="cv-placeholder">Menu bar — drop menu items here</span> : null}
        </StudioMenuBar>
      )
      break
    case 'menuitem':
      inner = <span className="cv-label">{comp.bindings.text ? comp.bindings.text : label}</span>
      break
    case 'container':
    default:
      inner = <span className="cv-tag">{children.length === 0 ? 'Container — drop components here' : ''}</span>
      break
  }

  const className = [
    'cv',
    `cv-${comp.type}`,
    selected && !preview ? 'cv-selected' : '',
    preview ? 'cv-preview' : '',
    broken ? 'cv-broken' : '',
  ]
    .filter(Boolean)
    .join(' ')

  return (
    <div
      ref={elRef}
      className={className}
      style={baseStyle}
      title={
        broken
          ? `${info.label} — ${comp.name} (broken link or incomplete formula — Publish is blocked until this is fixed)`
          : `${info.label} — ${comp.name}`
      }
      onPointerDown={(e) => startDrag(e, 'move')}
      onClick={handleClick}
      onDoubleClick={(e) => {
        if (preview) return
        e.stopPropagation()
        props.onDoubleClick(comp.id)
      }}
    >
      {inner}
      {children.map((child) => (
        <ComponentView key={child.id} {...props} comp={child} />
      ))}
      {selected && !preview && (
        <span
          className="cv-resize"
          title="Drag to resize"
          onPointerDown={(e) => startDrag(e, 'resize')}
        />
      )}
    </div>
  )
}
