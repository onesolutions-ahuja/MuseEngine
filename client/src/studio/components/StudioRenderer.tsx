import type { CSSProperties, MouseEvent, ReactNode } from 'react'
import type { DesignDiagnostic, StudioComponent, StudioPage } from '../design-model'
import { componentBoxStyle, componentVisualStyle } from './style'
import { StudioButton } from './Button'
import { StudioInput, StudioText } from './TextInput'
import { StudioList, StudioTable } from './ListTable'
import { StudioImage } from './ImageBlock'
import { StudioContainer, StudioMenuBar, StudioMenuItem } from './MenuBar'
import './components.css'

export interface StudioRendererProps {
  /** The component to render. */
  component: StudioComponent
  /** All components on the page (flat list) — used to find nested children. */
  components: StudioComponent[]
  /** Diagnostics for the page. A component listed here gets a red shadow. */
  diagnostics?: DesignDiagnostic[]
  /** Id of the selected component, if any. */
  selectedId?: string | null
  /** Called when the user clicks a component in the studio. */
  onSelect?: (id: string) => void
  /**
   * When true, the component lays out in the normal flow of its parent
   * (used for menu items inside a menubar) instead of its X/Y position.
   */
  inFlow?: boolean
  /**
   * Called when a component is activated (button or menu item clicked).
   * The canvas agent uses this for navigation, e.g. a menuitem's
   * props.targetPage. No API is called here.
   */
  onActivate?: (component: StudioComponent) => void
}

/** True when any diagnostic points at this component. */
export function componentHasError(componentId: string, diagnostics?: DesignDiagnostic[]): boolean {
  return (diagnostics ?? []).some((d) => d.componentId === componentId)
}

function childrenOf(components: StudioComponent[], parentId: string): StudioComponent[] {
  return components.filter((c) => c.parentId === parentId)
}

/**
 * Renders one StudioComponent from the frozen design model, positioned at
 * its X/Y with its width, height and style. Nested components (parentId)
 * render inside their parent.
 */
export function StudioRenderer({
  component,
  components,
  diagnostics,
  selectedId,
  onSelect,
  onActivate,
  inFlow,
}: StudioRendererProps) {
  const hasError = componentHasError(component.id, diagnostics)
  const selected = selectedId === component.id
  const children = childrenOf(components, component.id)

  const boxStyle: CSSProperties = inFlow
    ? {
        position: 'static',
        width: 'auto',
        height: 'auto',
        flexShrink: 0,
        ...componentVisualStyle(component, hasError),
      }
    : {
        ...componentBoxStyle(component),
        ...componentVisualStyle(component, hasError),
      }
  boxStyle.outline = selected ? '2px solid #0071e3' : undefined
  boxStyle.outlineOffset = selected ? 2 : undefined
  boxStyle.cursor = component.type === 'button' || component.type === 'menuitem' ? 'pointer' : 'default'

  const handleClick = (e: MouseEvent) => {
    e.stopPropagation()
    onSelect?.(component.id)
  }

  const leafProps = { component, hasError, onActivate }

  let inner: ReactNode
  switch (component.type) {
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
    case 'menuitem':
      inner = <StudioMenuItem {...leafProps} />
      break
    case 'menubar':
      inner = (
        <StudioMenuBar component={component} hasError={hasError}>
          {children.map((child) => (
            <StudioRenderer
              key={child.id}
              component={child}
              components={components}
              diagnostics={diagnostics}
              selectedId={selectedId}
              onSelect={onSelect}
              onActivate={onActivate}
              inFlow
            />
          ))}
        </StudioMenuBar>
      )
      break
    case 'container':
    default:
      inner = (
        <StudioContainer component={component} hasError={hasError} onSelect={onSelect}>
          {children.map((child) => (
            <StudioRenderer
              key={child.id}
              component={child}
              components={components}
              diagnostics={diagnostics}
              selectedId={selectedId}
              onSelect={onSelect}
              onActivate={onActivate}
            />
          ))}
        </StudioContainer>
      )
      break
  }

  return (
    <div
      className="studio-component"
      data-component-id={component.id}
      data-component-type={component.type}
      data-has-error={hasError || undefined}
      style={boxStyle}
      onClick={handleClick}
      title={hasError ? 'Broken link or incomplete formula — Publish is blocked until this is fixed' : undefined}
    >
      {inner}
    </div>
  )
}

export interface StudioPageComponentsProps {
  /** The page whose top-level components to render. */
  page: StudioPage
  diagnostics?: DesignDiagnostic[]
  selectedId?: string | null
  onSelect?: (id: string) => void
  onActivate?: (component: StudioComponent) => void
}

/** Renders every top-level component of a page. The canvas agent owns the page frame. */
export function StudioPageComponents({
  page,
  diagnostics,
  selectedId,
  onSelect,
  onActivate,
}: StudioPageComponentsProps) {
  return (
    <>
      {page.components
        .filter((c) => c.parentId === null)
        .map((component) => (
          <StudioRenderer
            key={component.id}
            component={component}
            components={page.components}
            diagnostics={diagnostics}
            selectedId={selectedId}
            onSelect={onSelect}
            onActivate={onActivate}
          />
        ))}
    </>
  )
}
