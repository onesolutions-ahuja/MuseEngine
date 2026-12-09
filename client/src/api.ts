// API client for MuseEngine. The API stays at /api (proxied to
// http://localhost:5000 in dev by vite.config.ts). No new routes are
// invented here: every call below matches an endpoint that exists in
// this copy (Modules 1, 2 and 4). Modules 5-8 have no endpoints in
// this copy yet, so their screens are honest placeholders.
import type { DesignDiagnostic } from './studio/design-model'

const TOKEN_KEY = 'museengine_token'

export function getToken(): string | null {
  return localStorage.getItem(TOKEN_KEY)
}
export function setToken(token: string): void {
  localStorage.setItem(TOKEN_KEY, token)
}
export function clearToken(): void {
  localStorage.removeItem(TOKEN_KEY)
}

export class ApiError extends Error {
  status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

async function readError(res: Response): Promise<string> {
  try {
    const data = await res.json()
    if (typeof data?.error === 'string' && data.error) return data.error
  } catch {
    /* fall through */
  }
  return `Request failed (${res.status})`
}

export async function api<T>(path: string, init?: RequestInit): Promise<T> {
  const token = getToken()
  const res = await fetch(path, {
    ...init,
    headers: {
      'Content-Type': 'application/json',
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(init?.headers ?? {}),
    },
  })
  if (!res.ok) throw new ApiError(res.status, await readError(res))
  if (res.status === 204) return undefined as T
  return (await res.json()) as T
}

export interface LoginStep2Result {
  token: string
  tenantId: string
  userId: string
  expiresAt: string
}

export async function loginStep1(email: string): Promise<string> {
  const data = await api<{ nextStep: string }>('/api/login/step1', {
    method: 'POST',
    body: JSON.stringify({ email }),
  })
  return data.nextStep
}

export async function loginStep2(email: string, password: string): Promise<LoginStep2Result> {
  const data = await api<LoginStep2Result>('/api/login/step2', {
    method: 'POST',
    body: JSON.stringify({ email, password }),
  })
  setToken(data.token)
  return data
}

export async function logout(): Promise<void> {
  try {
    await api('/api/login/logout', { method: 'POST' })
  } catch {
    /* token may already be expired; clearing it locally is enough */
  }
  clearToken()
}

export interface Me {
  tenantId: string
  userId: string
  audience: string
  expiresAt: string
}
export const getMe = () => api<Me>('/api/me')
export const getHealth = () => api<{ status: string; time: string }>('/health')

export interface EffectivePermissions {
  tenantId: string
  userId: string
  version: number
  objects: Record<string, { read: boolean; create: boolean; edit: boolean; delete: boolean; viewAll: boolean; modifyAll: boolean }>
  fields: Record<string, { read: boolean; edit: boolean }>
  system: string[]
  apps: Record<string, string[]>
}
export const getMyPermissions = () => api<EffectivePermissions>('/api/security/me/permissions')

export interface Role {
  id: string
  parentRoleId: string | null
  name: string
  description: string
}
export const getRoles = () => api<Role[]>('/api/security/roles')
export const createRole = (name: string, description: string, parentRoleId: string | null) =>
  api<{ id: string }>('/api/security/roles', {
    method: 'POST',
    body: JSON.stringify({ name, description, parentRoleId }),
  })
export const createPermissionSet = (name: string, description: string, isBaseProfile: boolean) =>
  api<{ id: string }>('/api/security/permission-sets', {
    method: 'POST',
    body: JSON.stringify({ name, description, isBaseProfile }),
  })
export const assignPermissionSet = (permissionSetId: string, userId: string) =>
  api(`/api/security/permission-sets/${permissionSetId}/assign`, {
    method: 'POST',
    body: JSON.stringify({ userId }),
  })
export const setObjectPermissions = (
  permissionSetId: string,
  objectApiName: string,
  perms: { read: boolean; create: boolean; edit: boolean; delete: boolean; viewAll: boolean; modifyAll: boolean },
) =>
  api(`/api/security/permission-sets/${permissionSetId}/objects/${objectApiName}`, {
    method: 'PUT',
    body: JSON.stringify(perms),
  })
export const setFieldPermissions = (permissionSetId: string, objectApiName: string, fieldApiName: string, read: boolean, edit: boolean) =>
  api(`/api/security/permission-sets/${permissionSetId}/objects/${objectApiName}/fields/${fieldApiName}`, {
    method: 'PUT',
    body: JSON.stringify({ read, edit }),
  })
export const setSystemPermission = (permissionSetId: string, systemPermission: string, granted: boolean) =>
  api(`/api/security/permission-sets/${permissionSetId}/system/${systemPermission}`, {
    method: 'PUT',
    body: JSON.stringify({ granted }),
  })
export const setUserRole = (userId: string, roleId: string | null) =>
  api(`/api/security/users/${userId}/role`, {
    method: 'PUT',
    body: JSON.stringify({ roleId }),
  })
export const getLandingApp = () => api<{ landingAppId: string | null }>('/api/security/me/landing-app')
export const setLandingApp = (landingAppId: string | null) =>
  api('/api/security/me/landing-app', {
    method: 'PUT',
    body: JSON.stringify({ landingAppId }),
  })

export interface Obj {
  id: string
  apiName: string
  label: string
  isSystem: boolean
  isDeletable: boolean
  nameFieldId: string | null
}
export const listObjects = () => api<Obj[]>('/api/objects')
export const createObject = (label: string) =>
  api<Obj>('/api/objects', { method: 'POST', body: JSON.stringify({ label }) })
export const deleteObject = (apiName: string) =>
  api(`/api/objects/${apiName}`, { method: 'DELETE' })

export interface FieldDef {
  id: string
  apiName: string
  label: string
  type: string
  storageKey: string
  required: boolean
  unique: boolean
  indexed: boolean
  lookupObjectId: string | null
  picklistValues: string[] | null
  secret: boolean
}
export const listFields = (apiName: string) => api<FieldDef[]>(`/api/objects/${apiName}/fields`)
export const createField = (
  apiName: string,
  body: { label: string; type: string; required: boolean; unique: boolean; indexed: boolean; picklistValues?: string[]; secret: boolean },
) =>
  api<FieldDef>(`/api/objects/${apiName}/fields`, {
    method: 'POST',
    body: JSON.stringify({ ...body, lookupObject: null }),
  })
export const renameField = (apiName: string, fieldApiName: string, label: string) =>
  api<FieldDef>(`/api/objects/${apiName}/fields/${fieldApiName}`, {
    method: 'PUT',
    body: JSON.stringify({ label }),
  })
export const deleteField = (apiName: string, fieldApiName: string) =>
  api(`/api/objects/${apiName}/fields/${fieldApiName}`, { method: 'DELETE' })

export interface FieldSet {
  id: string
  apiName: string
  label: string
  fields: FieldDef[]
}
export const listFieldSets = (apiName: string) => api<FieldSet[]>(`/api/objects/${apiName}/field-sets`)
export const createFieldSet = (apiName: string, label: string) =>
  api<FieldSet>(`/api/objects/${apiName}/field-sets`, {
    method: 'POST',
    body: JSON.stringify({ label }),
  })

export interface RecordItem {
  id: string
  objectApiName: string
  name: string
  ownerId: string | null
  values: Record<string, unknown>
  createdAt: string
  updatedAt: string
}
export const listRecords = (apiName: string) =>
  api<{ total: number; page: number; pageSize: number; records: RecordItem[] }>(`/api/objects/${apiName}/records`)
export const createRecord = (apiName: string, values: Record<string, unknown>) =>
  api<RecordItem>(`/api/objects/${apiName}/records`, {
    method: 'POST',
    body: JSON.stringify(values),
  })
export const deleteRecord = (apiName: string, recordId: string) =>
  api(`/api/objects/${apiName}/records/${recordId}`, { method: 'DELETE' })

export const FIELD_TYPES = [
  'text',
  'textarea',
  'email',
  'phone',
  'url',
  'number',
  'currency',
  'percent',
  'date',
  'datetime',
  'boolean',
  'picklist',
  'lookup',
  'secret',
] as const

export const SYSTEM_PERMISSIONS = [
  'manage_users',
  'manage_roles',
  'manage_apps',
  'publish_apps',
  'manage_store',
  'manage_objects',
  'manage_credentials',
] as const

// App Studio (Module 3): compile one event's VB6-style code on the
// server and get back the same DesignDiagnostic list Publish uses.
// The editor calls this debounced; it never blocks Save.
export const compileStudioCode = (appId: string, componentId: string, event: string, code: string) =>
  api<{ diagnostics: DesignDiagnostic[] }>('/api/studio/compile', {
    method: 'POST',
    body: JSON.stringify({ appId, componentId, event, code }),
  })

// App Studio (Module 3): resolve one @ path, e.g. @sale.item.categoryname.
// Used by the published-app runtime helper resolveData.
export const resolveStudioPath = (path: string, recordId?: string) =>
  api<{ path: string; value: unknown }>('/api/studio/resolve', {
    method: 'POST',
    body: JSON.stringify({ path, recordId }),
  })
