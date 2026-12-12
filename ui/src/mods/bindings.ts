import { useMemo } from "react";
import { bindValue, trigger, useValue } from "cs2/api";

const GROUP = "undolastaction";

export const canUse$ = bindValue<boolean>(GROUP, "canUse", false);
export const whiteGlass$ = bindValue<boolean>(GROUP, "whiteGlass", true);
export const optUndoFx$ = bindValue<boolean>(GROUP, "optUndoFx", false);
export const compatCanUndo$ = bindValue<boolean>(GROUP, "compatCanUndo", true);
export const undoBusy$ = bindValue<boolean>(GROUP, "undoBusy", false);
export const undoNotice$ = bindValue<string>(GROUP, "undoNotice", "");
export const canFocusIssue$ = bindValue<boolean>(GROUP, "canFocusIssue", false);
export const modConflict$ = bindValue<boolean>(GROUP, "modConflict", false);
export function focusRestoreIssue(): void {
    trigger(GROUP, "focusRestoreIssue");
}
export const restoreVerification$ = bindValue<string>(GROUP, "restoreVerification", "");
export const undoFinishedNotice$ = bindValue<string>(GROUP, "undoFinishedNotice", "");
export const canUndo$ = bindValue<boolean>(GROUP, "canUndo", false);
export const undoInProgress$ = bindValue<boolean>(GROUP, "undoInProgress", false);
export const undoNextCount$ = bindValue<number>(GROUP, "undoNextCount", 0);
export const undoRestoredCount$ = bindValue<number>(GROUP, "undoRestoredCount", 0);
export const undoTotalCount$ = bindValue<number>(GROUP, "undoTotalCount", 0);
export const undoNotCapturedCount$ = bindValue<number>(GROUP, "undoNotCapturedCount", 0);
export const undoIncludeBuildings$ = bindValue<boolean>(GROUP, "undoIncludeBuildings", true);
export const undoIncludeNetworks$ = bindValue<boolean>(GROUP, "undoIncludeNetworks", true);
export const undoIncludeAreas$ = bindValue<boolean>(GROUP, "undoIncludeAreas", true);
export const undoIncludeTrees$ = bindValue<boolean>(GROUP, "undoIncludeTrees", true);
export const undoIncludeProps$ = bindValue<boolean>(GROUP, "undoIncludeProps", true);
export const undoIncludeDecals$ = bindValue<boolean>(GROUP, "undoIncludeDecals", true);
export const undoCountBuildings$ = bindValue<number>(GROUP, "undoCountBuildings", 0);
export const undoCountNetworks$ = bindValue<number>(GROUP, "undoCountNetworks", 0);
export const undoCountAreas$ = bindValue<number>(GROUP, "undoCountAreas", 0);
export const undoCountTrees$ = bindValue<number>(GROUP, "undoCountTrees", 0);
export const undoCountProps$ = bindValue<number>(GROUP, "undoCountProps", 0);
export const undoCountDecals$ = bindValue<number>(GROUP, "undoCountDecals", 0);
export const undoHistoryDepth$ = bindValue<number>(GROUP, "undoHistoryDepth", 0);
export const undoSkippedCount$ = bindValue<number>(GROUP, "undoSkippedCount", 0);
export const undoZeroMatch$ = bindValue<boolean>(GROUP, "undoZeroMatch", false);
export const undoFinishedRestoredCount$ = bindValue<number>(GROUP, "undoFinishedRestoredCount", 0);
export const undoFinishedSkippedCount$ = bindValue<number>(GROUP, "undoFinishedSkippedCount", 0);
export const undoFinishedTotalCount$ = bindValue<number>(GROUP, "undoFinishedTotalCount", 0);
export const undoFinishedNotCapturedCount$ = bindValue<number>(GROUP, "undoFinishedNotCapturedCount", 0);
export const undoCaptureFailedCount$ = bindValue<number>(GROUP, "undoCaptureFailedCount", 0);
export const globalUndoEnabled$ = bindValue<boolean>(GROUP, "globalUndoEnabled", true);
export const globalUndoTrackBuild$ = bindValue<boolean>(GROUP, "globalUndoTrackBuild", true);
export const globalUndoTrackBulldoze$ = bindValue<boolean>(GROUP, "globalUndoTrackBulldoze", true);
export const globalUndoTrackUpgrade$ = bindValue<boolean>(GROUP, "globalUndoTrackUpgrade", true);
export const globalUndoTrackZone$ = bindValue<boolean>(GROUP, "globalUndoTrackZone", true);
export const globalUndoTrackTerrain$ = bindValue<boolean>(GROUP, "globalUndoTrackTerrain", true);
export const globalUndoTrackRelocate$ = bindValue<boolean>(GROUP, "globalUndoTrackRelocate", true);
export const globalUndoTrackAreaDistrict$ = bindValue<boolean>(GROUP, "globalUndoTrackAreaDistrict", true);
export const globalUndoTrackSurfacesAndLots$ = bindValue<boolean>(GROUP, "globalUndoTrackSurfacesAndLots", true);
export const globalUndoTrackRoutes$ = bindValue<boolean>(GROUP, "globalUndoTrackRoutes", true);
export const optUndoToast$ = bindValue<boolean>(GROUP, "optUndoToast", true);
export const globalUndoPreviewOverlay$ = bindValue<boolean>(GROUP, "globalUndoPreviewOverlay", false);
export const undoToastSeq$ = bindValue<number>(GROUP, "undoToastSeq", 0);
export const undoToastIsRedo$ = bindValue<boolean>(GROUP, "undoToastIsRedo", false);
export const undoToastKind$ = bindValue<string>(GROUP, "undoToastKind", "none");
export const undoToastLabel$ = bindValue<string>(GROUP, "undoToastLabel", "");
export const undoToastSkipReason$ = bindValue<string>(GROUP, "undoToastSkipReason", "");
export const batchUndoCurrent$ = bindValue<number>(GROUP, "batchUndoCurrent", 0);
export const batchUndoTotal$ = bindValue<number>(GROUP, "batchUndoTotal", 0);
export const optSpatialBatching$ = bindValue<boolean>(GROUP, "optSpatialBatching", false);
export const globalUndoTrackRouteStyle$ = bindValue<boolean>(GROUP, "globalUndoTrackRouteStyle", false);
export const globalUndoTrackPoliciesAndNames$ = bindValue<boolean>(GROUP, "globalUndoTrackPoliciesAndNames", false);
export const globalUndoTerrainMemKB$ = bindValue<number>(GROUP, "globalUndoTerrainMemKB", 0);
export const globalUndoYielding$ = bindValue<boolean>(GROUP, "globalUndoYielding", false);
export const globalUndoYieldingTool$ = bindValue<string>(GROUP, "globalUndoYieldingTool", "");
export const globalUndoActiveKind$ = bindValue<string>(GROUP, "globalUndoActiveKind", "none");
export const globalUndoTopKind$ = bindValue<string>(GROUP, "globalUndoTopKind", "none");
export const globalUndoTopCount$ = bindValue<number>(GROUP, "globalUndoTopCount", 0);
export const globalUndoHistoryJson$ = bindValue<string>(GROUP, "globalUndoHistoryJson", "[]");
export const globalUndoPanelOpen$ = bindValue<boolean>(GROUP, "globalUndoPanelOpen", false);
export const canRedo$ = bindValue<boolean>(GROUP, "canRedo", false);
export const redoHistoryDepth$ = bindValue<number>(GROUP, "redoHistoryDepth", 0);
export const redoTopStepKind$ = bindValue<string>(GROUP, "redoTopStepKind", "none");
export const redoTopStepCount$ = bindValue<number>(GROUP, "redoTopStepCount", 0);
export const globalUndoActiveIsRedo$ = bindValue<boolean>(GROUP, "globalUndoActiveIsRedo", false);
export const globalUndoRedoEnabled$ = bindValue<boolean>(GROUP, "globalUndoRedoEnabled", true);
export const globalUndoCoalesceBrush$ = bindValue<boolean>(GROUP, "globalUndoCoalesceBrush", true);

export function setOption(key: string, value: boolean): void {
    trigger(GROUP, "setOption", key, value);
}

export function undoLastDelete(): void {
    trigger(GROUP, "undo");
}

export function redoLastAction(): void {
    trigger(GROUP, "redo");
}

export function cancelUndo(): void {
    trigger(GROUP, "cancelUndo");
}

export function stopUndo(): void {
    trigger(GROUP, "stopUndo");
}

export function dismissUndoNotice(): void {
    trigger(GROUP, "dismissUndoNotice");
}

export function clearGlobalUndoHistory(): void {
    trigger(GROUP, "clearGlobalUndoHistory");
}

export function toggleGlobalUndoPanel(): void {
    trigger(GROUP, "toggleGlobalUndoPanel");
}

export function setGlobalUndoPanelOpen(open: boolean): void {
    trigger(GROUP, "setGlobalUndoPanelOpen", open);
}

export function setInputBlocked(blocked: boolean): void {
    trigger(GROUP, "setInputBlocked", blocked);
}

export function focusHistoryStep(stepId: number): void {
    trigger(GROUP, "focusHistoryStep", stepId);
}

export function hoverHistoryStep(stepId: number): void {
    trigger(GROUP, "hoverHistoryStep", stepId);
}

export function undoToHistoryStep(stepId: number): void {
    trigger(GROUP, "undoToHistoryStep", stepId);
}

export interface GlobalUndoHistoryEntry {
    id: number;
    kind: string;
    tool: string;
    count: number;
    created: number;
    deleted: number;
    inPlace: number;
    relocates?: number;
    districts?: number;
    surfaces?: number;
    routes?: number;
    zones: number;
    tiles?: number;
    terrainEvicted?: boolean;
    hasBounds?: boolean;
    label?: string;
    ts: number;
}

export function useGlobalUndoState() {
    const historyJson = useValue(globalUndoHistoryJson$);
    const history = useMemo<GlobalUndoHistoryEntry[]>(() => {
        if (!historyJson || historyJson === "[]") {
            return [];
        }
        try {
            const parsed = JSON.parse(historyJson);
            return Array.isArray(parsed) ? (parsed as GlobalUndoHistoryEntry[]) : [];
        } catch {
            return [];
        }
    }, [historyJson]);

    return {
        enabled: useValue(globalUndoEnabled$),
        trackBuild: useValue(globalUndoTrackBuild$),
        trackBulldoze: useValue(globalUndoTrackBulldoze$),
        trackUpgrade: useValue(globalUndoTrackUpgrade$),
        trackZone: useValue(globalUndoTrackZone$),
        trackTerrain: useValue(globalUndoTrackTerrain$),
        trackRelocate: useValue(globalUndoTrackRelocate$),
        trackAreaDistrict: useValue(globalUndoTrackAreaDistrict$),
        trackSurfacesAndLots: useValue(globalUndoTrackSurfacesAndLots$),
        trackRoutes: useValue(globalUndoTrackRoutes$),
        undoToastEnabled: useValue(optUndoToast$),
        previewOverlay: useValue(globalUndoPreviewOverlay$),
        toastSeq: useValue(undoToastSeq$),
        toastIsRedo: useValue(undoToastIsRedo$),
        toastKind: useValue(undoToastKind$),
        toastLabel: useValue(undoToastLabel$),
        toastSkipReason: useValue(undoToastSkipReason$),
        batchUndoCurrent: useValue(batchUndoCurrent$),
        batchUndoTotal: useValue(batchUndoTotal$),
        spatialBatching: useValue(optSpatialBatching$),
        trackRouteStyle: useValue(globalUndoTrackRouteStyle$),
        trackPoliciesAndNames: useValue(globalUndoTrackPoliciesAndNames$),
        terrainMemKB: useValue(globalUndoTerrainMemKB$),
        yielding: useValue(globalUndoYielding$),
        yieldingTool: useValue(globalUndoYieldingTool$),
        activeKind: useValue(globalUndoActiveKind$),
        topKind: useValue(globalUndoTopKind$),
        topCount: useValue(globalUndoTopCount$),
        panelOpen: useValue(globalUndoPanelOpen$),
        canRedo: useValue(canRedo$),
        redoDepth: useValue(redoHistoryDepth$),
        redoTopKind: useValue(redoTopStepKind$),
        redoTopCount: useValue(redoTopStepCount$),
        activeIsRedo: useValue(globalUndoActiveIsRedo$),
        redoEnabled: useValue(globalUndoRedoEnabled$),
        coalesceBrush: useValue(globalUndoCoalesceBrush$),
        history,
    };
}

export function useUndoState() {
    return {
        busy: useValue(undoBusy$),
        notice: useValue(undoNotice$),
        verification: useValue(restoreVerification$),
        finishedNotice: useValue(undoFinishedNotice$),
        canUndo: useValue(canUndo$),
        compatCanUndo: useValue(compatCanUndo$),
        inProgress: useValue(undoInProgress$),
        nextCount: useValue(undoNextCount$),
        restoredCount: useValue(undoRestoredCount$),
        skippedCount: useValue(undoSkippedCount$),
        totalCount: useValue(undoTotalCount$),
        notCaptured: useValue(undoNotCapturedCount$),
        historyDepth: useValue(undoHistoryDepth$),
        zeroMatch: useValue(undoZeroMatch$),
        finishedRestoredCount: useValue(undoFinishedRestoredCount$),
        finishedSkippedCount: useValue(undoFinishedSkippedCount$),
        finishedTotalCount: useValue(undoFinishedTotalCount$),
        finishedNotCaptured: useValue(undoFinishedNotCapturedCount$),
        captureFailedCount: useValue(undoCaptureFailedCount$),
        include: {
            buildings: useValue(undoIncludeBuildings$),
            networks: useValue(undoIncludeNetworks$),
            areas: useValue(undoIncludeAreas$),
            trees: useValue(undoIncludeTrees$),
            props: useValue(undoIncludeProps$),
            decals: useValue(undoIncludeDecals$),
        },
        counts: {
            buildings: useValue(undoCountBuildings$),
            networks: useValue(undoCountNetworks$),
            areas: useValue(undoCountAreas$),
            trees: useValue(undoCountTrees$),
            props: useValue(undoCountProps$),
            decals: useValue(undoCountDecals$),
        },
    };
}
