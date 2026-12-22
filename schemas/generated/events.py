# Generated from schemas/run-events.json. Do not edit manually.
from dataclasses import dataclass
from typing import Any, Optional

EVENT_TYPES = {
    "RunArchivedV1": "run.archived",
    "RunCancelledV1": "run.cancelled",
    "RunClaimedV1": "run.claimed",
    "RunClaimedV2": "run.claimed",
    "RunCompactedV1": "run.compacted",
    "RunDeliveredV1": "run.delivered",
    "RunDeliveredV2": "run.delivered",
    "RunEnqueuedV1": "run.enqueued",
    "RunIdleV1": "run.idle",
    "RunIdleV2": "run.idle",
    "RunRecoveredV1": "run.recovered",
    "RunRecoveredV2": "run.recovered",
}

EVENT_VERSIONS = {
    "RunArchivedV1": 1,
    "RunCancelledV1": 1,
    "RunClaimedV1": 1,
    "RunClaimedV2": 2,
    "RunCompactedV1": 1,
    "RunDeliveredV1": 1,
    "RunDeliveredV2": 2,
    "RunEnqueuedV1": 1,
    "RunIdleV1": 1,
    "RunIdleV2": 2,
    "RunRecoveredV1": 1,
    "RunRecoveredV2": 2,
}

@dataclass
class RunArchivedV1Payload:
    cutoff: int
    archived: int

def validate_run_archived_v1(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "cutoff" not in payload: errors.append("cutoff: missing")
    if "archived" not in payload: errors.append("archived: missing")
    return errors

@dataclass
class RunCancelledV1Payload:
    pass

def validate_run_cancelled_v1(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    return errors

@dataclass
class RunClaimedV1Payload:
    pass

def validate_run_claimed_v1(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    return errors

@dataclass
class RunClaimedV2Payload:
    owner_id: str
    lease_until: Optional[str]

def validate_run_claimed_v2(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "ownerId" not in payload: errors.append("ownerId: missing")
    if "leaseUntil" not in payload: errors.append("leaseUntil: missing")
    return errors

@dataclass
class RunCompactedV1Payload:
    cutoff: int
    status: str

def validate_run_compacted_v1(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "cutoff" not in payload: errors.append("cutoff: missing")
    if "status" not in payload: errors.append("status: missing")
    return errors

@dataclass
class RunDeliveredV1Payload:
    request_id: str

def validate_run_delivered_v1(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "requestId" not in payload: errors.append("requestId: missing")
    return errors

@dataclass
class RunDeliveredV2Payload:
    request_id: str
    owner_id: str

def validate_run_delivered_v2(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "requestId" not in payload: errors.append("requestId: missing")
    if "ownerId" not in payload: errors.append("ownerId: missing")
    return errors

@dataclass
class RunEnqueuedV1Payload:
    id: str
    delivery: int
    text: str
    enqueued_at: Optional[str]

def validate_run_enqueued_v1(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "Id" not in payload: errors.append("Id: missing")
    if "Delivery" not in payload: errors.append("Delivery: missing")
    if "Text" not in payload: errors.append("Text: missing")
    if "EnqueuedAt" not in payload: errors.append("EnqueuedAt: missing")
    return errors

@dataclass
class RunIdleV1Payload:
    pass

def validate_run_idle_v1(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    return errors

@dataclass
class RunIdleV2Payload:
    owner_id: str

def validate_run_idle_v2(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    if "ownerId" not in payload: errors.append("ownerId: missing")
    return errors

@dataclass
class RunRecoveredV1Payload:
    pass

def validate_run_recovered_v1(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    return errors

@dataclass
class RunRecoveredV2Payload:
    pass

def validate_run_recovered_v2(payload: dict[str, Any]) -> list[str]:
    errors: list[str] = []
    return errors

