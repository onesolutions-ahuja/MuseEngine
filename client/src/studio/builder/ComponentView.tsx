// One component on the canvas, rendered from the design model.
// Handles pointer drag to move, the corner handle to resize, click to
// select, and — in preview mode — menu-item clicks that navigate
// between pages. Nested components render inside their parent.
import { useRef } from 'react'
import type { RefObject } from 'react'
import type { StudioComponent, StudioPage } from '../design-model'
import { NO_DATA_TEXT } from '../design-model'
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

  function startDrag(e: React.PointerEvent, mode: 'move' | 'resize') {
    if (preview) return
    e.stopPropagation()
    e.preventDefault()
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
  }

  const s = comp.style
  const baseStyle: React.CSSProperties = {
    position: 'absolute',
    left: comp.x,
    top: comp.y,
    width: comp.width,
    height: comp.height,
    backgroundColor: s.backgroundColor,
    borderColor: s.borderColor,
    borderWidth: s.borderWidth,
    borderStyle: s.borderWidth > 0 ? 'solid' : 'none',
    borderRadius: s.borderRadius,
    boxShadow: s.shadow,
    color: s.color,
    fontSize: s.fontSize,
    fontWeight: s.fontWeight,
    padding: s.padding,
    textAlign: s.textAlign,
    overflow: 'hidden',
  }

  const label = String(comp.props.label ?? comp.props.text ?? comp.name)
  const info = paletteItem(comp.type)

  let inner: React.ReactNode
  switch (comp.type) {
    case 'button':
      inner = <span className="cv-label">{comp.bindings.text ? comp.bindings.text : label}</span>
      break
    case 'text':
      inner = <span className="cv-label">{comp.bindings.text ? comp.bindings.text : label}</span>
      break
    case 'input':
      inner = <span className="cv-placeholder">{String(comp.props.placeholder ?? '')}</span>
      break
    case 'list':
      inner = <span className="cv-placeholder">{NO_DATA_TEXT}</span>
      break
    case 'table':
      inner = (
        <span className="cv-table">
          <span className="cv-table-head">Table</span>
          <span className="cv-placeholder">{NO_DATA_TEXT}</span>
        </span>
      )
      break
    case 'image': {
      const src = comp.bindings.src ?? String(comp.props.src ?? '')
      inner = <span className="cv-placeholder">{src ? `Image: ${src}` : 'Image'}</span>
      break
    }
    case 'menubar':
      inner = <span className="cv-menubar">{children.length === 0 ? 'Menu bar — drop menu items here' : null}</span>
      break
    case 'menuitem':
      inner = <span className="cv-label">{label}</span>
      break
    case 'container':
      inner = <span className="cv-tag">{children.length === 0 ? 'Container — drop components here' : ''}</span>
      break
  }

  const broken = props.brokenIds?.has(comp.id) ?? false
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
