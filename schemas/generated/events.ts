// Generated from schemas/run-events.json. Do not edit manually.

export const EventTypes = {
  RunArchivedV1: "run.archived",
  RunCancelledV1: "run.cancelled",
  RunClaimedV1: "run.claimed",
  RunClaimedV2: "run.claimed",
  RunCompactedV1: "run.compacted",
  RunDeliveredV1: "run.delivered",
  RunDeliveredV2: "run.delivered",
  RunEnqueuedV1: "run.enqueued",
  RunIdleV1: "run.idle",
  RunIdleV2: "run.idle",
  RunRecoveredV1: "run.recovered",
  RunRecoveredV2: "run.recovered",
} as const;

export const EventVersions = {
  RunArchivedV1: 1,
  RunCancelledV1: 1,
  RunClaimedV1: 1,
  RunClaimedV2: 2,
  RunCompactedV1: 1,
  RunDeliveredV1: 1,
  RunDeliveredV2: 2,
  RunEnqueuedV1: 1,
  RunIdleV1: 1,
  RunIdleV2: 2,
  RunRecoveredV1: 1,
  RunRecoveredV2: 2,
} as const;

export interface RunArchivedV1Payload {
  cutoff: number;
  archived: number;
}

export function validateRunArchivedV1(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  if (!('cutoff' in record)) errors.push('cutoff: missing');
  if (!('archived' in record)) errors.push('archived: missing');
  return errors;
}

export interface RunCancelledV1Payload {
}

export function validateRunCancelledV1(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  return errors;
}

export interface RunClaimedV1Payload {
}

export function validateRunClaimedV1(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  return errors;
}

export interface RunClaimedV2Payload {
  ownerId: string;
  leaseUntil: string | undefined;
}

export function validateRunClaimedV2(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  if (!('ownerId' in record)) errors.push('ownerId: missing');
  if (!('leaseUntil' in record)) errors.push('leaseUntil: missing');
  return errors;
}

export interface RunCompactedV1Payload {
  cutoff: number;
  status: string;
}

export function validateRunCompactedV1(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  if (!('cutoff' in record)) errors.push('cutoff: missing');
  if (!('status' in record)) errors.push('status: missing');
  return errors;
}

export interface RunDeliveredV1Payload {
  requestId: string;
}

export function validateRunDeliveredV1(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  if (!('requestId' in record)) errors.push('requestId: missing');
  return errors;
}

export interface RunDeliveredV2Payload {
  requestId: string;
  ownerId: string;
}

export function validateRunDeliveredV2(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  if (!('requestId' in record)) errors.push('requestId: missing');
  if (!('ownerId' in record)) errors.push('ownerId: missing');
  return errors;
}

export interface RunEnqueuedV1Payload {
  Id: string;
  Delivery: number;
  Text: string;
  EnqueuedAt: string | undefined;
}

export function validateRunEnqueuedV1(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  if (!('Id' in record)) errors.push('Id: missing');
  if (!('Delivery' in record)) errors.push('Delivery: missing');
  if (!('Text' in record)) errors.push('Text: missing');
  if (!('EnqueuedAt' in record)) errors.push('EnqueuedAt: missing');
  return errors;
}

export interface RunIdleV1Payload {
}

export function validateRunIdleV1(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  return errors;
}

export interface RunIdleV2Payload {
  ownerId: string;
}

export function validateRunIdleV2(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  if (!('ownerId' in record)) errors.push('ownerId: missing');
  return errors;
}

export interface RunRecoveredV1Payload {
}

export function validateRunRecoveredV1(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  return errors;
}

export interface RunRecoveredV2Payload {
}

export function validateRunRecoveredV2(payload: unknown): string[] {
  const errors: string[] = [];
  if (typeof payload !== 'object' || payload === null) return ['payload is not an object'];
  const record = payload as Record<string, unknown>;
  return errors;
}

