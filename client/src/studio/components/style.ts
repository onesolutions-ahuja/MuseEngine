import type { CSSProperties } from 'react'
import type { StudioComponent } from '../design-model'

/** Red shadow shown on a component with a broken link or incomplete formula.
 *  Publish blocks these; Save never does — the shadow is the visible warning. */
export const ERROR_SHADOW = '0 0 0 2px #ff3b30, 0 0 10px rgba(255, 59, 48, 0.45)'

/** The box a component occupies on the canvas: its X, Y, width and height. */
export function componentBoxStyle(component: StudioComponent): CSSProperties {
  return {
    position: 'absolute',
    left: component.x,
    top: component.y,
    width: component.width,
    height: component.height,
  }
}

/** The component's own visual style, written out in full — no shortcuts. */
export function componentVisualStyle(component: StudioComponent, hasError: boolean): CSSProperties {
  const s = component.style
  return {
    backgroundColor: s.backgroundColor,
    borderColor: s.borderColor,
    borderWidth: s.borderWidth,
    borderStyle: s.borderWidth > 0 ? 'solid' : 'none',
    borderRadius: s.borderRadius,
    boxShadow: hasError ? ERROR_SHADOW : s.shadow,
    color: s.color,
    fontSize: s.fontSize,
    fontWeight: s.fontWeight,
    padding: s.padding,
    textAlign: s.textAlign,
  }
}

/** True when a prop value is an @ binding, e.g. @sale.item.categoryname. */
export function isBindingValue(value: unknown): value is string {
  return typeof value === 'string' && value.startsWith('@') && value.length > 1
}

/**
 * The text to show for a component in the studio.
 * A binding wins over a plain value: the canvas shows the @ path itself,
 * because live data is only resolved when the app runs.
 */
export function displayText(component: StudioComponent, propName: string, fallback: string): string {
  const binding = component.bindings[propName]
  if (binding) return binding
  const value = component.props[propName]
  if (typeof value === 'string' && value.length > 0) return value
  return fallback
}

/** Read a string prop, or undefined when it is missing or not a string. */
export function stringProp(component: StudioComponent, name: string): string | undefined {
  const value = component.props[name]
  return typeof value === 'string' ? value : undefined
}

/** Read an array prop (e.g. rows for a list/table), or [] when it is missing. */
export function arrayProp(component: StudioComponent, name: string): unknown[] {
  const value = component.props[name]
  return Array.isArray(value) ? value : []
}
