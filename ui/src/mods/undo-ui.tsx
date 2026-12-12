import React from "react";
import geminiUndoIconUrl from "./gemini-undo-icon.svg";
import glowIconUrl from "./glow-icon.svg";
import undoIconUrl from "./undo-icon.svg";
import styles from "./undo-progress-banner.module.scss";

export const GEMINI_UNDO_ICON = geminiUndoIconUrl;
export const GLOW_ICON = glowIconUrl;
export const UNDO_ICON = undoIconUrl;

export function hslToRgbaCss(hDeg: number, sPct: number, lPct: number, alpha = 1): string {
    const h = ((hDeg % 360) + 360) % 360;
    const s = Math.max(0, Math.min(100, sPct)) / 100;
    const l = Math.max(0, Math.min(100, lPct)) / 100;
    const c = (1 - Math.abs(2 * l - 1)) * s;
    const x = c * (1 - Math.abs(((h / 60) % 2) - 1));
    const m = l - c / 2;
    let r = 0;
    let g = 0;
    let b = 0;
    if (h < 60) { r = c; g = x; }
    else if (h < 120) { r = x; g = c; }
    else if (h < 180) { g = c; b = x; }
    else if (h < 240) { g = x; b = c; }
    else if (h < 300) { r = x; b = c; }
    else { r = c; b = x; }
    const R = Math.round((r + m) * 255);
    const G = Math.round((g + m) * 255);
    const B = Math.round((b + m) * 255);
    return alpha >= 0.999 ? `rgb(${R}, ${G}, ${B})` : `rgba(${R}, ${G}, ${B}, ${alpha.toFixed(3)})`;
}

export interface UndoUiState {
    busy: boolean;
    notice: string;
    finishedNotice: string;
    verification: string;
    canUndo: boolean;
    inProgress: boolean;
    nextCount: number;
    restoredCount: number;
    skippedCount: number;
    totalCount: number;
    notCaptured: number;
    historyDepth: number;
    zeroMatch: boolean;
    finishedRestoredCount: number;
    finishedSkippedCount: number;
    finishedTotalCount: number;
    finishedNotCaptured: number;
    captureFailedCount: number;
    include: {
        buildings: boolean;
        networks: boolean;
        areas: boolean;
        trees: boolean;
        props: boolean;
        decals: boolean;
    };
    counts: {
        buildings: number;
        networks: number;
        areas: number;
        trees: number;
        props: number;
        decals: number;
    };
}

export function renderRichTooltip(title: string, desc: string): JSX.Element {
    return (
        <div className={styles.tooltipContainer}>
            <div className={styles.tooltipTitle}>{title}</div>
            <div className={styles.tooltipDesc}>{desc}</div>
        </div>
    );
}

const UNDO_NOTICE_FALLBACKS: Record<string, string> = {
    RestoreChecking: "Checking rebuilt assets…",
    RestoreReview: "Check these objects in the city before continuing.",
    UndoGeometryOnly: "Undo rebuilds geometry, not households or simulation state.",
    UndoBarrierTimeout: "Undo paused while waiting for the game to commit deletion. Resume to check again.",
    UndoUnavailable: "Undo is unavailable for this game build.",
    UndoPartial: "Only part of this deletion was recorded (8,000-record snapshot limit).",
    UndoPaused: "Undo paused; deletion is locked until resumed. Click Resume or Undo to continue.",
    UndoWaitingOwner: "Waiting for parent buildings to become ready...",
    UndoRoadConflict: "Undo stopped because the road network changed. Conflicting road changes were skipped.",
    UndoError: "Undo stopped due to an error; remaining objects were not rebuilt. Reload your save to recover.",
    UndoStalled:
        "Creation requests submitted, but some attached objects were skipped after waiting too long for parent buildings and remain unbuilt. Reload your save to recover; actual rebuilding is not verified.",
    UndoSubmitted:
        "Requests submitted. Check access and service in the city.",
    UndoSubmittedPartial:
        "Requests submitted with omissions. Check the city.",
    UndoTempConflict: "Restore stopped because the preview could not be isolated. Close other tools and check the city and history before retrying.",
    UndoStopped: "Undo stopped. The remaining items were not submitted for rebuild.",
    RedoSubmitted: "Redo requests submitted.",
    RedoSubmittedPartial: "Redo completed with omissions (some items were skipped).",
    RedoStopped: "Redo stopped. Remaining items were not re-applied.",
};

export function formatUndoFinishedSummary(
    undo: UndoUiState,
    t: (id: string, fallback: string) => string
): string {
    const finishedParts: string[] = [];
    if (undo.finishedNotice) {
        finishedParts.push(
            t("UndoLastAction.UndoFinishedSummary", "Submitted {0} / {1}")
                .replace("{0}", String(undo.finishedRestoredCount))
                .replace("{1}", String(undo.finishedTotalCount))
        );
        if (undo.verification) {
            const [found, uncertain, pending, omitted, issue, id, ordinal] = undo.verification.split("|");
            finishedParts.push(t("UndoLastAction.VerifyCounts", "Matched {0} · Unconfirmed {1} · Checking {2}")
                .replace("{0}", found).replace("{1}", uncertain).replace("{2}", pending));
            if (Number(omitted)) finishedParts.push(t("UndoLastAction.OmittedStops", "Skipped stops {0}").replace("{0}", omitted));
            if (issue) {
                const labels: Record<string, string> = {
                    junction: "Road #{0} · endpoint connection",
                    entrance: "Building #{0} · road entrance",
                    stop: "Route #{0} · stop {1}",
                    owner: "Object #{0} · owner or attachment",
                    ambiguous: "Object #{0} · multiple matches",
                    identity: "Object #{0} · missing or changed",
                };
                finishedParts.push(t("UndoLastAction.Verify_" + issue, labels[issue]).replace("{0}", id).replace("{1}", ordinal));
            }
        }
        if (undo.finishedNotice === "UndoStopped") {
            const remainingNotRebuilt = Math.max(
                0,
                undo.finishedTotalCount - undo.finishedRestoredCount - undo.finishedSkippedCount
            );
            finishedParts.push(
                `${t("UndoLastAction.UndoRemainingNotRebuiltLabel", "Remaining not rebuilt")}: ${remainingNotRebuilt}`
            );
        }
        if (undo.finishedSkippedCount > 0) {
            finishedParts.push(`${t("UndoLastAction.UndoSkippedLabel", "Skipped")}: ${undo.finishedSkippedCount}`);
        }
        if (undo.finishedNotCaptured > 0) {
            finishedParts.push(`${t("UndoLastAction.UndoNotCapturedLabel", "Not captured")}: ${undo.finishedNotCaptured}`);
        }
    }

    return finishedParts.join(" · ");
}

export function translateUndoNoticeKey(key: string, t: (id: string, fallback: string) => string): string {
    return t("UndoLastAction." + key, UNDO_NOTICE_FALLBACKS[key] ?? key);
}
