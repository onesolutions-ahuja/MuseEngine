// The design canvas: one page at its designed layout size, scaled to
// fit the space available. Accepts palette drops (a drop on a
// container nests the new component inside it), and renders the
// page's top-level components.
import { useEffect, useRef, useState } from 'react'
import type { RefObject } from 'react'
import type { ComponentType, DesignDiagnostic, StudioPage } from '../design-model'
import { pageSize } from '../design-model'
import { StudioPageComponents } from '../components'
import ComponentView from './ComponentView'
import { containerAtPoint } from './geometry'

interface Props {
  page: StudioPage
  pages: StudioPage[]
  selectedId: string | null
  preview: boolean
  diagnostics?: DesignDiagnostic[]
  onSelect: (id: string | null) => void
  onDoubleClick: (id: string) => void
  onDropPalette: (type: ComponentType, x: number, y: number, parentId: string | null) => void
  onMove: (id: string, x: number, y: number) => void
  onMoveEnd: (id: string, absX: number, absY: number) => void
  onResize: (id: string, width: number, height: number) => void
  onNavigate: (pageId: string) => void
}

export default function Canvas(props: Props) {
  const { page } = props
  const wrapRef = useRef<HTMLDivElement | null>(null)
  const canvasRef = useRef<HTMLDivElement | null>(null)
  const [scale, setScale] = useState(1)

  const size = pageSize(page)

  // Scale the canvas to fit the available width, never larger than 1.
  useEffect(() => {
    const el = wrapRef.current
    if (!el) return
    const measure = () => {
      const avail = el.clientWidth - 32
      setScale(Math.min(1, avail / size.width))
    }
    measure()
    const ro = new ResizeObserver(measure)
    ro.observe(el)
    return () => ro.disconnect()
  }, [size.width, size.height])

  function pointFromEvent(e: React.DragEvent): { x: number; y: number } | null {
    const c = canvasRef.current
    if (!c) return null
    const r = c.getBoundingClientRect()
    return {
      x: Math.max(0, Math.round((e.clientX - r.left) / scale)),
      y: Math.max(0, Math.round((e.clientY - r.top) / scale)),
    }
  }

  function handleDrop(e: React.DragEvent) {
    e.preventDefault()
    const type = e.dataTransfer.getData('application/x-studio-type') as ComponentType
    const point = pointFromEvent(e)
    if (!type || !point) return
    // A drop on a container nests the new component inside it.
    const container = containerAtPoint(page.components, point.x, point.y)
    props.onDropPalette(type, point.x, point.y, container ? container.id : null)
  }

  const topLevel = page.components.filter((c) => c.parentId === null)
  const brokenIds = new Set(
    (props.diagnostics ?? []).map((d) => d.componentId).filter((id): id is string => id !== null),
  )

  return (
    <div className="canvas-wrap" ref={wrapRef} onClick={() => props.onSelect(null)}>
      <div className="canvas-meta small muted">
        {page.name} · {page.layout}
        {page.layout === 'custom' ? ` · ${page.width} × ${page.height}` : ` · ${size.width} × ${size.height}`}
        {page.isLandingPage ? ' · Landing page' : ''}
        {props.preview ? ' · Preview — click a menu item to move between pages' : ''}
      </div>
      <div
        className="canvas-scroll"
        style={{ height: size.height * scale + 24 }}
      >
        <div
          ref={canvasRef as RefObject<HTMLDivElement>}
          className="canvas"
          style={{ width: size.width, height: size.height, transform: `scale(${scale})` }}
          onDragOver={(e) => e.preventDefault()}
          onDrop={handleDrop}
          onClick={(e) => e.stopPropagation()}
        >
          {topLevel.length === 0 && (
            <div className="canvas-empty">
              Drag a component from the palette onto this page.
            </div>
          )}
          {props.preview ? (
            <StudioPageComponents
              page={page}
              diagnostics={props.diagnostics ?? []}
              selectedId={props.selectedId}
              onSelect={(id) => props.onSelect(id)}
              onActivate={(comp) => {
                const target = String(comp.props.targetPage ?? '')
                const targetPage = props.pages.find((p) => p.name === target)
                if (targetPage) props.onNavigate(targetPage.id)
              }}
            />
          ) : (
            topLevel.map((comp) => (
              <ComponentView
                key={comp.id}
                comp={comp}
                components={page.components}
                page={page}
                pages={props.pages}
                scale={scale}
                selectedId={props.selectedId}
                preview={props.preview}
                brokenIds={brokenIds}
                canvasRef={canvasRef as RefObject<HTMLDivElement | null>}
                onSelect={(id) => props.onSelect(id)}
                onDoubleClick={props.onDoubleClick}
                onMove={props.onMove}
                onMoveEnd={props.onMoveEnd}
                onResize={props.onResize}
                onNavigate={props.onNavigate}
              />
            ))
          )}
        </div>
      </div>
    </div>
  )
}
