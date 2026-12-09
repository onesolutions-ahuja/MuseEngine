import { NO_DATA_TEXT } from '../design-model'
import { arrayProp } from './style'
import type { LeafProps } from './Button'

function renderCell(value: unknown): string {
  if (value === null || value === undefined) return ''
  if (typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean') {
    return String(value)
  }
  return JSON.stringify(value)
}

/**
 * A list of rows, or a table with columns.
 * Rows come from props.rows (an array). When there are no rows the list
 * shows "No data", exactly like a normal table does today.
 * A @ binding on `rows` means the rows come from data at run time; in the
 * studio the list still shows "No data" until rows are supplied.
 */
export function StudioList({ component }: LeafProps) {
  const rows = arrayProp(component, 'rows')
  if (rows.length === 0) {
    return <div className="studio-no-data">{NO_DATA_TEXT}</div>
  }
  return (
    <ul className="studio-list">
      {rows.map((row, i) => (
        <li key={i} className="studio-list-row">
          {typeof row === 'object' && row !== null
            ? Object.values(row as Record<string, unknown>)
                .map((v) => renderCell(v))
                .join(' · ')
            : renderCell(row)}
        </li>
      ))}
    </ul>
  )
}

export function StudioTable({ component }: LeafProps) {
  const rows = arrayProp(component, 'rows')
  const columns = arrayProp(component, 'columns').map((c) => String(c))
  if (rows.length === 0) {
    return <div className="studio-no-data">{NO_DATA_TEXT}</div>
  }
  const headers =
    columns.length > 0
      ? columns
      : Object.keys(rows[0] as Record<string, unknown>)
  return (
    <table className="studio-table">
      <thead>
        <tr>
          {headers.map((h) => (
            <th key={h}>{h}</th>
          ))}
        </tr>
      </thead>
      <tbody>
        {rows.map((row, i) => (
          <tr key={i}>
            {headers.map((h) => (
              <td key={h}>
                {renderCell((row as Record<string, unknown>)[h])}
              </td>
            ))}
          </tr>
        ))}
      </tbody>
    </table>
  )
}
