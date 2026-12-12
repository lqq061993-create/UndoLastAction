import React from "react";
import { useValue } from "cs2/api";
import { useLocalization } from "cs2/l10n";
import { Button, Tooltip } from "cs2/ui";
import {
    canUse$,
    clearGlobalUndoHistory,
    dismissUndoNotice,
    focusHistoryStep,
    canFocusIssue$,
    modConflict$,
    focusRestoreIssue,
    GlobalUndoHistoryEntry,
    hoverHistoryStep,
    optUndoFx$,
    whiteGlass$,
    redoLastAction,
    setGlobalUndoPanelOpen,
    setInputBlocked,
    setOption,
    stopUndo,
    toggleGlobalUndoPanel,
    undoLastDelete,
    undoToHistoryStep,
    useGlobalUndoState,
    useUndoState,
} from "./bindings";
import { UndoProgressBanner } from "./undo-progress-banner";
import {
    formatUndoFinishedSummary,
    HISTORY_ICON,
    GLOW_ICON,
    renderRichTooltip,
    translateUndoNoticeKey,
    UNDO_ICON,
} from "./undo-ui";
import { focusDisabledKey } from "./focus";
import skyline from "./skyline.svg";
import focusIcon from "./target.svg";
import jumpIcon from "./jump.svg";
import layersIcon from "./layers.svg";
import styles from "./global-undo-hud.module.scss";

function formatKindLabel(kind: string, t: (id: string, fallback: string) => string): string {
    switch (kind) {
        case "bulk_delete":
            return t("UndoLastAction.GlobalUndoKindBulkDelete", "Bulk Delete");
        case "bulldoze":
            return t("UndoLastAction.GlobalUndoKindBulldoze", "Bulldoze");
        case "build":
            return t("UndoLastAction.GlobalUndoKindBuild", "Build");
        case "upgrade":
            return t("UndoLastAction.GlobalUndoKindUpgrade", "Upgrade / Replace");
        case "service_upgrade":
            return t("UndoLastAction.GlobalUndoKindServiceUpgrade", "Building Upgrade");
        case "zone":
            return t("UndoLastAction.GlobalUndoKindZone", "Zoning");
        case "terrain":
            return t("UndoLastAction.GlobalUndoKindTerrain", "Terrain");
        case "relocate":
            return t("UndoLastAction.GlobalUndoKindRelocate", "Relocate");
        case "district":
            return t("UndoLastAction.GlobalUndoKindDistrict", "District / Area");
        case "surface":
            return t("UndoLastAction.GlobalUndoKindSurface", "Surface / Lot");
        case "route":
            return t("UndoLastAction.GlobalUndoKindRoute", "Transport Route");
        case "metadata":
            return t("UndoLastAction.GlobalUndoKindMetadata", "Style / Policy / Name");
        case "mixed":
            return t("UndoLastAction.GlobalUndoKindMixed", "Mixed Action");
        default:
            return t("UndoLastAction.GlobalUndoTitle", "Undo Last Action");
    }
}

function formatSkipReasons(raw: string, t: (id: string, fallback: string) => string): string {
    if (!raw) {
        return "";
    }
    const items = raw.split(";").filter(Boolean);
    const out: string[] = [];
    for (let i = 0; i < items.length; i++) {
        const [code, countStr] = items[i].split(":");
        const n = countStr || "1";
        switch (code) {
            case "missing_stop":
                out.push(t("UndoLastAction.SkipReasonMissingStop", "Missing stops ({0})").replace("{0}", n));
                break;
            case "road_conflict":
                out.push(t("UndoLastAction.SkipReasonRoadConflict", "Road changed ({0})").replace("{0}", n));
                break;
            case "moved_target":
                out.push(t("UndoLastAction.SkipReasonMovedTarget", "Target changed ({0})").replace("{0}", n));
                break;
            case "occupied_lot":
                out.push(t("UndoLastAction.SkipReasonOccupiedLot", "Lot occupied ({0})").replace("{0}", n));
                break;
            default:
                break;
        }
    }
    return out.join(" · ");
}

function formatEntryDetail(entry: GlobalUndoHistoryEntry, t: (id: string, fallback: string) => string): string {
    const parts: string[] = [];
    const entityCount =
        (entry.created || 0) +
        (entry.deleted || 0) +
        (entry.inPlace || 0) +
        (entry.relocates || 0) +
        (entry.districts || 0) +
        (entry.surfaces || 0);
    if (entityCount > 0) {
        parts.push(`${entityCount} ${t("UndoLastAction.GlobalUndoItemsUnit", "items")}`);
    }
    if (entry.routes && entry.routes > 0) {
        parts.push(`${entry.routes} ${t("UndoLastAction.GlobalUndoRoutesUnit", "routes")}`);
    }
    if (entry.zones > 0) {
        parts.push(`${entry.zones} ${t("UndoLastAction.GlobalUndoZonesUnit", "blocks")}`);
    }
    if (entry.tiles && entry.tiles > 0) {
        parts.push(`${entry.tiles} ${t("UndoLastAction.GlobalUndoTerrainUnit", "tiles")}`);
    }
    if (parts.length === 0) {
        parts.push(`${entry.count} ${t("UndoLastAction.GlobalUndoItemsUnit", "items")}`);
    }
    return parts.join(" · ");
}

function isEditableElement(el: EventTarget | null): boolean {
    const node = el as HTMLElement | null;
    if (!node) {
        return false;
    }
    const tag = node.tagName ? node.tagName.toUpperCase() : "";
    return tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT" || !!node.isContentEditable;
}

const modalSelector = '[aria-modal="true"], [role="alertdialog"], dialog[open]';

function isInputBlocked(): boolean {
    return isEditableElement(document.activeElement) || document.querySelector(modalSelector) != null;
}

function formatRelativeTime(
    ts: number,
    nowSec: number,
    stepId: number,
    t: (id: string, fallback: string) => string
): string {
    if (!ts || ts <= 0) {
        return `#${stepId}`;
    }
    const diff = Math.max(0, nowSec - ts);
    if (diff < 5) {
        return t("UndoLastAction.GlobalUndoTimeJustNow", "Just now");
    }
    if (diff < 60) {
        return t("UndoLastAction.GlobalUndoTimeSeconds", "{0}s ago").replace("{0}", String(diff));
    }
    if (diff < 3600) {
        return t("UndoLastAction.GlobalUndoTimeMinutes", "{0}m ago").replace("{0}", String(Math.floor(diff / 60)));
    }
    return t("UndoLastAction.GlobalUndoTimeHours", "{0}h ago").replace("{0}", String(Math.floor(diff / 3600)));
}

export function GlobalUndoTopButton(): JSX.Element | null {
    const canUse = useValue(canUse$);
    const whiteGlass = useValue(whiteGlass$);
    const theme = whiteGlass ? styles.whiteGlass : "";
    const undo = useUndoState();
    const globalUndo = useGlobalUndoState();
    const { translate } = useLocalization();

    if (!canUse) {
        return null;
    }

    const t = (id: string, fallback: string): string => translate(id, fallback) ?? fallback;
    const isPaused = undo.busy && !undo.inProgress;
    const safeTotal = undo.totalCount > 0 ? undo.totalCount : 1;
    const pct = Math.min(100, Math.max(0, Math.round(((undo.restoredCount + undo.skippedCount) / safeTotal) * 100)));

    const tooltipTitle = t("UndoLastAction.GlobalUndoTitle", "Undo Last Action");
    const baseDesc = t(
        "UndoLastAction.GlobalUndoTopBtnTooltip",
        "Left-click: Open undo history panel • Right-click: Undo last action (Ctrl+Z)"
    );
    const tooltipDesc = globalUndo.yielding
        ? `${baseDesc}\n${t("UndoLastAction.GlobalUndoYieldingBanner", "Ctrl+Z yielded to {0}").replace(
              "{0}",
              globalUndo.yieldingTool || "External Tool"
          )}`
        : baseDesc;

    const isActive = globalUndo.panelOpen || undo.busy;
    const btnClass = globalUndo.yielding
        ? styles.topBtnYielding
        : isActive
        ? styles.topBtnActive
        : styles.topBtn;

    const suppressRightClick = (e: React.MouseEvent) => {
        if (e.button === 2) {
            e.preventDefault();
            e.stopPropagation();
        }
    };

    const handleContextMenu = (e: React.MouseEvent) => {
        e.preventDefault();
        e.stopPropagation();
        if (undo.canUndo && undo.compatCanUndo && !globalUndo.yielding) {
            undoLastDelete();
        }
    };

    return (
        <div className={`${styles.topBtnWrap} ${theme}`} onMouseDownCapture={suppressRightClick} onMouseUpCapture={suppressRightClick}
            onContextMenu={handleContextMenu}>
            <Tooltip tooltip={renderRichTooltip(tooltipTitle, tooltipDesc)} delayTime={0}>
                <Button
                    variant="floating"
                    src={HISTORY_ICON}
                    selected={isActive}
                    focusKey={focusDisabledKey}
                    className={btnClass}
                    onSelect={toggleGlobalUndoPanel}
                />
            </Tooltip>
            {undo.inProgress ? (
                <div className={styles.topBtnBadgeBusy}>{pct}%</div>
            ) : isPaused ? (
                <div className={styles.topBtnBadgePaused}>||</div>
            ) : undo.historyDepth > 0 ? (
                <div className={styles.topBtnBadge}>{undo.historyDepth}</div>
            ) : null}
        </div>
    );
}

export function GlobalUndoOverlay(): JSX.Element | null {
    const canUse = useValue(canUse$);
    const whiteGlass = useValue(whiteGlass$);
    const theme = whiteGlass ? styles.whiteGlass : "";
    const undoFx = useValue(optUndoFx$);
    const undo = useUndoState();
    const globalUndo = useGlobalUndoState();
    const { translate } = useLocalization();

    const t = (id: string, fallback: string): string => translate(id, fallback) ?? fallback;
    const isZh = t("UndoLastAction.UndoBtn", "Undo") !== "Undo";
    const isPaused = undo.busy && !undo.inProgress;
    const isCleanSuccessNotice =
        undo.finishedNotice === "UndoSubmitted" || undo.finishedNotice === "RedoSubmitted";
    const canFocusIssue = useValue(canFocusIssue$);
    const modConflict = useValue(modConflict$);
    const useCompactToast = globalUndo.undoToastEnabled && !undo.verification;
    const [showCategories, setShowCategories] = React.useState(true);
    const [visibleToastSeq, setVisibleToastSeq] = React.useState<number>(0);

    React.useEffect(() => {
        if (!canUse || !globalUndo.undoToastEnabled || globalUndo.panelOpen || globalUndo.toastSeq <= 0) {
            return;
        }
        setVisibleToastSeq(globalUndo.toastSeq);
        const durationMs = globalUndo.toastSkipReason ? 2800 : 1800;
        const timer = window.setTimeout(() => {
            setVisibleToastSeq((prev) => (prev === globalUndo.toastSeq ? 0 : prev));
        }, durationMs);
        return () => window.clearTimeout(timer);
    }, [canUse, globalUndo.undoToastEnabled, globalUndo.panelOpen, globalUndo.toastSeq, globalUndo.toastSkipReason]);

    const showCompactToast =
        canUse &&
        !globalUndo.panelOpen &&
        !undo.inProgress &&
        !isPaused &&
        useCompactToast &&
        visibleToastSeq > 0 &&
        visibleToastSeq === globalUndo.toastSeq &&
        (!undo.finishedNotice || isCleanSuccessNotice);

    const showStandaloneFloating =
        canUse &&
        !globalUndo.panelOpen &&
        (undo.inProgress || isPaused || (!!undo.finishedNotice && !(useCompactToast && isCleanSuccessNotice)));

    React.useEffect(() => {
        if (!canUse) return;
        let blocked = false;
        function update() {
            const next = isInputBlocked();
            if (next !== blocked) {
                blocked = next;
                setInputBlocked(blocked);
            }
        }
        // Some Cohtml dialogs never take focus. Poll their state at a fixed rate,
        // independently of how often city statistics and tooltips update the DOM.
        const dialogTimer = window.setInterval(update, 250);
        document.addEventListener("focusin", update);
        document.addEventListener("focusout", update);
        update();
        return () => {
            window.clearInterval(dialogTimer);
            document.removeEventListener("focusin", update);
            document.removeEventListener("focusout", update);
            if (blocked) setInputBlocked(false);
        };
    }, [canUse]);

    const [nowSec, setNowSec] = React.useState<number>(() => Math.floor(Date.now() / 1000));
    const [confirmJumpStepId, setConfirmJumpStepId] = React.useState<number>(-1);

    React.useEffect(() => {
        if (!globalUndo.panelOpen) {
            setConfirmJumpStepId(-1);
            return;
        }
        setNowSec(Math.floor(Date.now() / 1000));
        const timer = window.setInterval(() => {
            setNowSec(Math.floor(Date.now() / 1000));
        }, 5000);
        return () => {
            window.clearInterval(timer);
        };
    }, [globalUndo.panelOpen]);

    React.useEffect(() => {
        if (confirmJumpStepId > 0 && !globalUndo.history.some((h) => h.id === confirmJumpStepId)) {
            setConfirmJumpStepId(-1);
        }
    }, [confirmJumpStepId, globalUndo.history]);

    React.useEffect(() => {
        if (!canUse || !globalUndo.panelOpen) {
            return;
        }
        const onKeyDown = (e: KeyboardEvent) => {
            if (e.defaultPrevented || e.repeat) return;
            const isEscape = e.key === "Escape" || e.key === "Esc" || e.code === "Escape" || e.keyCode === 27;
            if (!isEscape || isEditableElement(e.target) || isInputBlocked()) return;
            e.preventDefault();
            e.stopPropagation();
            setGlobalUndoPanelOpen(false);
        };
        window.addEventListener("keydown", onKeyDown);
        return () => {
            window.removeEventListener("keydown", onKeyDown);
        };
    }, [canUse, globalUndo.panelOpen]);

    React.useEffect(() => {
        if (!canUse || undo.inProgress || isPaused || !isCleanSuccessNotice) {
            return;
        }
        const delayMs = !globalUndo.panelOpen && useCompactToast ? 2000 : 3500;
        const timer = window.setTimeout(() => {
            dismissUndoNotice();
        }, delayMs);
        return () => window.clearTimeout(timer);
    }, [canUse, globalUndo.panelOpen, useCompactToast, undo.inProgress, isPaused, isCleanSuccessNotice, globalUndo.toastSeq]);

    if (!canUse) {
        return null;
    }

    if (!globalUndo.panelOpen && !showStandaloneFloating && !showCompactToast) {
        return null;
    }

    const categoryToggleSpecs: { key: string; label: string; enabled: boolean; raw: boolean }[] = [
        {
            key: "undoTrackBuild",
            label: t("UndoLastAction.GlobalUndoTrackBuild", "Build"),
            enabled: globalUndo.enabled && globalUndo.trackBuild,
            raw: globalUndo.trackBuild,
        },
        {
            key: "undoTrackBulldoze",
            label: t("UndoLastAction.GlobalUndoTrackBulldoze", "Bulldoze"),
            enabled: globalUndo.enabled && globalUndo.trackBulldoze,
            raw: globalUndo.trackBulldoze,
        },
        {
            key: "undoTrackUpgrade",
            label: t("UndoLastAction.GlobalUndoTrackUpgrade", "Upgrade"),
            enabled: globalUndo.enabled && globalUndo.trackUpgrade,
            raw: globalUndo.trackUpgrade,
        },
        {
            key: "undoTrackZone",
            label: t("UndoLastAction.GlobalUndoTrackZone", "Zone"),
            enabled: globalUndo.enabled && globalUndo.trackZone,
            raw: globalUndo.trackZone,
        },
        {
            key: "undoTrackTerrain",
            label: t("UndoLastAction.GlobalUndoTrackTerrain", "Terrain"),
            enabled: globalUndo.enabled && globalUndo.trackTerrain,
            raw: globalUndo.trackTerrain,
        },
        {
            key: "undoTrackRelocate",
            label: t("UndoLastAction.GlobalUndoTrackRelocate", "Relocate"),
            enabled: globalUndo.enabled && globalUndo.trackRelocate,
            raw: globalUndo.trackRelocate,
        },
        {
            key: "undoTrackAreaDistrict",
            label: t("UndoLastAction.GlobalUndoTrackAreaDistrict", "District"),
            enabled: globalUndo.enabled && globalUndo.trackAreaDistrict,
            raw: globalUndo.trackAreaDistrict,
        },
        {
            key: "undoTrackSurfacesAndLots",
            label: t("UndoLastAction.GlobalUndoTrackSurfacesAndLots", "Surface"),
            enabled: globalUndo.enabled && globalUndo.trackSurfacesAndLots,
            raw: globalUndo.trackSurfacesAndLots,
        },
        {
            key: "undoTrackRoutes",
            label: t("UndoLastAction.GlobalUndoTrackRoutes", "Route"),
            enabled: globalUndo.enabled && globalUndo.trackRoutes,
            raw: globalUndo.trackRoutes,
        },
    ];

    const skipReasonText = formatSkipReasons(globalUndo.toastSkipReason, t);
    const baseFinishedSummary = formatUndoFinishedSummary(undo, t);
    const finishedSummary = skipReasonText
        ? baseFinishedSummary
            ? `${baseFinishedSummary} · ${skipReasonText}`
            : skipReasonText
        : baseFinishedSummary;

    const enableRemainingCategories = () => {
        if (undo.counts.buildings > 0) setOption("undoBuildings", true);
        if (undo.counts.networks > 0) setOption("undoNetworks", true);
        if (undo.counts.areas > 0) setOption("undoAreas", true);
        if (undo.counts.trees > 0) setOption("undoTrees", true);
        if (undo.counts.props > 0) setOption("undoProps", true);
        if (undo.counts.decals > 0) setOption("undoDecals", true);
    };

    return (
        <React.Fragment>
            {globalUndo.panelOpen && (
                <div className={`${styles.popoverAnchor} ${theme}`}>
                    <div className={styles.popoverCard} onWheel={(event) => event.stopPropagation()}>
                        <div className={styles.auroraStrip} aria-hidden="true"><span className={styles.lightRay} /></div>
                        <div className={styles.popoverHeader}>
                            <img className={styles.skyline} src={skyline} alt="" />
                            <div className={styles.popoverTitleRow}>
                                <div className={styles.headerMedallion}>
                                    <img src={HISTORY_ICON} className={styles.popoverTitleIcon} alt="" />
                                </div>
                                <span className={styles.popoverTitleText}>
                                    {t("UndoLastAction.GlobalUndoTitle", "Undo Last Action")}
                                </span>
                                <span className={styles.popoverCountPill}>{undo.historyDepth}</span>
                            </div>
                            <Button
                                variant="flat"
                                focusKey={focusDisabledKey}
                                aria-label={isZh ? "关闭" : "Close"}
                                className={styles.popoverCloseBtn}
                                onSelect={() => setGlobalUndoPanelOpen(false)}
                            >
                                ×
                            </Button>
                        </div>

                        <div className={styles.popoverBody}>
                            {modConflict && (
                                <div className={styles.infoBanner} role="alert">
                                    {t("UndoLastAction.ModConflict", "A duplicate or legacy mod is loaded. Keep one copy and disable the old bundled version.")}
                                </div>
                            )}
                            {globalUndo.yielding && (
                                <div className={styles.warnBanner}>
                                    {t("UndoLastAction.GlobalUndoYieldingBanner", "Ctrl+Z yielded to {0}").replace(
                                        "{0}",
                                        globalUndo.yieldingTool || "Move It"
                                    )}
                                </div>
                            )}

                            {!undo.compatCanUndo && (
                                <div className={styles.warnBanner}>
                                    {t(
                                        "UndoLastAction.UndoDisabledCompatDesc",
                                        "Undo is disabled on this game build: it has not been verified, or the rebuild components are missing."
                                    )}
                                </div>
                            )}

                            {!undo.busy && undo.zeroMatch && undo.compatCanUndo && (
                                <div className={styles.warnBanner}>
                                    <div>{t("UndoLastAction.UndoZeroMatchHint",
                                        "The top undo step has no matching categories ({0} steps queued).")
                                        .replace("{0}", String(undo.historyDepth))}</div>
                                    <Button variant="flat" focusKey={focusDisabledKey}
                                        className={styles.secondaryBtn} onSelect={enableRemainingCategories}>
                                        {t("UndoLastAction.UndoEnableRemainingCategories", "Enable remaining categories")}
                                    </Button>
                                </div>
                            )}

                            {undo.finishedNotice && (
                                <div className={styles.infoBanner}>
                                    <div className={styles.bannerTextCol}>
                                        <div className={styles.bannerMainText}>{translateUndoNoticeKey(undo.finishedNotice, t)}</div>
                                        <div className={styles.floatingSub}>{finishedSummary}</div>
                                        {canFocusIssue && (
                                            <Button variant="flat" focusKey={focusDisabledKey} className={styles.dismissSmallBtn} onSelect={focusRestoreIssue}>
                                                {t("UndoLastAction.FocusIssue", "Locate first unconfirmed target")}
                                            </Button>
                                        )}
                                    </div>
                                    <Button
                                        variant="flat"
                                        focusKey={focusDisabledKey}
                                        className={styles.dismissSmallBtn}
                                        onSelect={dismissUndoNotice}
                                    >
                                        {t("UndoLastAction.UndoDismissBtn", "Dismiss")}
                                    </Button>
                                </div>
                            )}

                            {undo.inProgress && (
                                <div className={styles.popoverProgressWrap}>
                                    {globalUndo.batchUndoTotal > 1 && (
                                        <div className={styles.batchProgressPill}>
                                            {t("UndoLastAction.GlobalUndoBatchProgress", "Batch undo: step {0} / {1}")
                                                .replace("{0}", String(globalUndo.batchUndoCurrent))
                                                .replace("{1}", String(globalUndo.batchUndoTotal))}
                                        </div>
                                    )}
                                    {undo.notice === "UndoWaitingPreview" && (
                                        <div className={styles.floatingSub}>{translateUndoNoticeKey(undo.notice, t)}</div>
                                    )}
                                    <UndoProgressBanner
                                        restoredCount={undo.restoredCount}
                                        skippedCount={undo.skippedCount}
                                        totalCount={undo.totalCount}
                                        whiteGlass={whiteGlass}
                                        undoFx={undoFx}
                                        t={t}
                                    />
                                </div>
                            )}

                            {!undo.inProgress && (
                                <div className={styles.actionRow}>
                                    {isPaused ? (
                                        <React.Fragment>
                                            <Button
                                                variant="flat"
                                                focusKey={focusDisabledKey}
                                                className={styles.primaryUndoBtn}
                                                onSelect={() => {
                                                    if (globalUndo.activeIsRedo) redoLastAction();
                                                    else undoLastDelete();
                                                }}
                                            >
                                                <span className={styles.buttonRay} aria-hidden="true" />
                                                <img src={UNDO_ICON} className={styles.actionBtnIcon} alt="" />
                                                <span>{t("UndoLastAction.UndoResumeBtn", "Resume")}</span>
                                            </Button>
                                            <Button
                                                variant="flat"
                                                focusKey={focusDisabledKey}
                                                className={styles.dangerBtn}
                                                onSelect={stopUndo}
                                            >
                                                {t("UndoLastAction.UndoStopBtn", "Stop")}
                                            </Button>
                                        </React.Fragment>
                                    ) : (
                                        <React.Fragment>
                                            <Button
                                                variant="flat"
                                                disabled={!undo.canUndo || !undo.compatCanUndo}
                                                focusKey={focusDisabledKey}
                                                className={
                                                    undo.canUndo && undo.compatCanUndo
                                                        ? styles.primaryUndoBtn
                                                        : styles.primaryUndoBtnDisabled
                                                }
                                                onSelect={() => {
                                                    if (undo.canUndo && undo.compatCanUndo) {
                                                        undoLastDelete();
                                                    }
                                                }}
                                            >
                                                <span className={styles.buttonRay} aria-hidden="true" />
                                                <img src={UNDO_ICON} className={styles.actionBtnIcon} alt="" />
                                                <span>
                                                    {t("UndoLastAction.GlobalUndoBtn", "Undo Last")}
                                                    {undo.nextCount > 0 ? ` (${undo.nextCount})` : ""}
                                                </span>
                                            </Button>
                                            {globalUndo.redoEnabled && (
                                                <Button
                                                    variant="flat"
                                                    disabled={!globalUndo.canRedo || !undo.compatCanUndo || undo.busy}
                                                    focusKey={focusDisabledKey}
                                                    className={
                                                        globalUndo.canRedo && undo.compatCanUndo && !undo.busy
                                                            ? styles.secondaryBtn
                                                            : styles.secondaryBtnDisabled
                                                    }
                                                    onSelect={() => {
                                                        if (globalUndo.canRedo && undo.compatCanUndo && !undo.busy) {
                                                            redoLastAction();
                                                        }
                                                    }}
                                                >
                                                    <span>
                                                        {t("UndoLastAction.GlobalRedoBtn", "Redo")}
                                                        {globalUndo.redoDepth > 0 ? ` (${globalUndo.redoDepth})` : ""}
                                                    </span>
                                                </Button>
                                            )}
                                            <Button
                                                variant="flat"
                                                disabled={undo.historyDepth === 0 || undo.busy}
                                                focusKey={focusDisabledKey}
                                                className={
                                                    undo.historyDepth > 0 && !undo.busy
                                                        ? styles.secondaryBtn
                                                        : styles.secondaryBtnDisabled
                                                }
                                                onSelect={() => {
                                                    if (undo.historyDepth > 0 && !undo.busy) {
                                                        clearGlobalUndoHistory();
                                                    }
                                                }}
                                            >
                                                {t("UndoLastAction.GlobalUndoClearBtn", "Clear")}
                                            </Button>
                                        </React.Fragment>
                                    )}
                                </div>
                            )}

                            <div className={styles.historyListWrap}>
                                <div className={styles.historyList}>
                                    {globalUndo.history.length === 0 ? (
                                        <div className={styles.historyEmpty}>
                                            <div className={styles.emptyStarRing}>
                                                <img src={HISTORY_ICON} className={styles.emptyStarIcon} alt="" />
                                            </div>
                                            <span className={styles.emptyTitleText}>
                                                {t("UndoLastAction.GlobalUndoEmpty", "No undo steps recorded yet.")}
                                            </span>
                                            <span className={styles.emptySubText}>
                                                {isZh
                                                    ? "建造、拆除、升级、分区或地形修改会自动记录"
                                                    : "Build, bulldoze, upgrade, zone, or terrain actions appear here"}
                                            </span>
                                        </div>
                                    ) : (
                                        globalUndo.history.map((entry, idx) => {
                                            const isConfirmingJump = confirmJumpStepId === entry.id;
                                            const canJumpHere = idx >= 1 && undo.canUndo && undo.compatCanUndo && !undo.busy;
                                            return (
                                            <div
                                                key={entry.id}
                                                className={idx === 0 ? styles.historyRowTop : styles.historyRow}
                                                onMouseEnter={() => {
                                                    if (entry.hasBounds) hoverHistoryStep(entry.id);
                                                }}
                                                onMouseLeave={() => hoverHistoryStep(-1)}
                                                onDoubleClick={() => {
                                                    if (entry.hasBounds) focusHistoryStep(entry.id);
                                                }}
                                            >
                                                <div className={styles.historyRowMain}>
                                                    <div className={styles.historyLeft}>
                                                        <span
                                                            className={
                                                                idx === 0 ? styles.historyIndexTagTop : styles.historyIndexTag
                                                            }
                                                        >
                                                            {idx === 0
                                                                ? t("UndoLastAction.GlobalUndoLatestTag", "Next")
                                                                : `#${idx + 1}`}
                                                        </span>
                                                        <div className={styles.historyInfo}>
                                                            <span className={styles.historyKindText}>
                                                                {formatKindLabel(entry.kind, t)}
                                                                {entry.label ? ` · ${entry.label}` : ""}
                                                            </span>
                                                            <span className={styles.historyMetaText}>
                                                                {formatEntryDetail(entry, t)}
                                                            </span>
                                                        </div>
                                                    </div>
                                                    <div className={styles.historyRightGroup}>
                                                        <span className={styles.historyRight}>
                                                            {formatRelativeTime(entry.ts, nowSec, entry.id, t)}
                                                        </span>
                                                        {canJumpHere && (
                                                            <Tooltip
                                                                tooltip={t(
                                                                    "UndoLastAction.GlobalUndoJumpToStepTooltip",
                                                                    "Undo multiple steps back through this entry"
                                                                )}
                                                                delayTime={0}
                                                            >
                                                                <Button
                                                                    variant="flat"
                                                                    focusKey={focusDisabledKey}
                                                                    className={styles.historyJumpBtn}
                                                                    onSelect={() => setConfirmJumpStepId(isConfirmingJump ? -1 : entry.id)}
                                                                >
                                                                    <img className={styles.rowIcon} src={jumpIcon} alt={t("UndoLastAction.GlobalUndoJumpToStepTooltip", "Undo through this entry")} />
                                                                </Button>
                                                            </Tooltip>
                                                        )}
                                                        {entry.hasBounds && (
                                                            <Tooltip
                                                                tooltip={t(
                                                                    "UndoLastAction.GlobalUndoFocusCameraTooltip",
                                                                    "Focus camera on this step's location (or double-click row)"
                                                                )}
                                                                delayTime={0}
                                                            >
                                                                <Button
                                                                    variant="flat"
                                                                    focusKey={focusDisabledKey}
                                                                    className={styles.historyFocusBtn}
                                                                    onSelect={() => focusHistoryStep(entry.id)}
                                                                >
                                                                    <img className={styles.rowIcon} src={focusIcon} alt={t("UndoLastAction.GlobalUndoFocusCameraTooltip", "Focus camera")} />
                                                                </Button>
                                                            </Tooltip>
                                                        )}
                                                    </div>
                                                </div>
                                                {isConfirmingJump && (
                                                    <div className={styles.jumpConfirmRow}>
                                                        <span className={styles.jumpConfirmText}>
                                                            {t("UndoLastAction.GlobalUndoJumpConfirm", "Undo {0} steps?").replace(
                                                                "{0}",
                                                                String(idx + 1)
                                                            )}
                                                        </span>
                                                        <div className={styles.jumpConfirmBtns}>
                                                            <Button
                                                                variant="flat"
                                                                focusKey={focusDisabledKey}
                                                                className={styles.jumpConfirmOkBtn}
                                                                onSelect={() => {
                                                                    setConfirmJumpStepId(-1);
                                                                    undoToHistoryStep(entry.id);
                                                                }}
                                                            >
                                                                {t("UndoLastAction.GlobalUndoConfirmBtn", "Confirm")}
                                                            </Button>
                                                            <Button
                                                                variant="flat"
                                                                focusKey={focusDisabledKey}
                                                                className={styles.jumpConfirmCancelBtn}
                                                                onSelect={() => setConfirmJumpStepId(-1)}
                                                            >
                                                                {t("UndoLastAction.GlobalUndoCancelBtn", "Cancel")}
                                                            </Button>
                                                        </div>
                                                    </div>
                                                )}
                                            </div>
                                            );
                                        })
                                    )}
                                </div>
                            </div>

                            <div className={styles.trackingSection}>
                                <div className={styles.trackingHeader}>
                                    <Button variant="flat" focusKey={focusDisabledKey} className={styles.trackingTitleGroup}
                                        aria-expanded={showCategories} onSelect={() => setShowCategories(open => !open)}>
                                        <img src={layersIcon} className={styles.trackingStarIcon} alt="" />
                                        <span className={styles.trackingLabel}>
                                            {t("UndoLastAction.GlobalUndoTrackingLabel", "Tracking")}
                                        </span>
                                        <span className={styles.foldIndicator}>{showCategories ? "−" : "+"}</span>
                                    </Button>
                                    <div className={styles.trackingRightGroup}>
                                        <Button
                                            variant="flat"
                                            focusKey={focusDisabledKey}
                                            className={globalUndo.previewOverlay ? styles.masterToggleOn : styles.masterToggleOff}
                                            onSelect={() => setOption("enableHistoryPreviewOverlay", !globalUndo.previewOverlay)}
                                        >
                                            {t("UndoLastAction.GlobalUndoPreviewOverlay", "Preview")}
                                        </Button>
                                        <Button
                                            variant="flat"
                                            focusKey={focusDisabledKey}
                                            className={undoFx ? styles.masterToggleOn : styles.masterToggleOff}
                                            onSelect={() => setOption("enableUndoProgressFx", !undoFx)}
                                        >
                                            {t("UndoLastAction.UndoProgressEffects", "Progress effects")}
                                        </Button>
                                        <Button
                                            variant="flat"
                                            focusKey={focusDisabledKey}
                                            className={globalUndo.enabled ? styles.masterToggleOn : styles.masterToggleOff}
                                            onSelect={() => setOption("globalUndoEnabled", !globalUndo.enabled)}
                                        >
                                            <span className={globalUndo.enabled ? styles.chipDotOn : styles.chipDotOff} />
                                            <span>{t("UndoLastAction.GlobalUndoMasterToggle", "Undo Last Action")}</span>
                                        </Button>
                                    </div>
                                </div>
                                {showCategories && <div className={styles.chipRow}>
                                    {categoryToggleSpecs.map((spec) => (
                                        <Button
                                            key={spec.key}
                                            variant="flat"
                                            focusKey={focusDisabledKey}
                                            className={spec.enabled ? styles.toggleChipOn : styles.toggleChipOff}
                                            onSelect={() => setOption(spec.key, !spec.raw)}
                                        >
                                            <span className={spec.enabled ? styles.chipDotOn : styles.chipDotOff} />
                                            <span>{spec.label}</span>
                                        </Button>
                                    ))}
                                </div>}
                            </div>
                        </div>

                        <div className={styles.popoverFooter}>
                            <div className={styles.themePicker} role="group" aria-label={isZh ? "界面风格" : "Theme"}>
                                {[true, false].map(light => (
                                    <Button key={String(light)} variant="flat" focusKey={focusDisabledKey}
                                        selected={light === whiteGlass} aria-pressed={light === whiteGlass}
                                        className={light === whiteGlass ? styles.themeSelected : styles.themeChoice}
                                        onSelect={() => { if (light !== whiteGlass) setOption("whiteGlass", light); }}>
                                        {light ? (isZh ? "白玻璃" : "Frost") : (isZh ? "琉璃" : "Prism")}
                                    </Button>
                                ))}
                            </div>
                            <span className={styles.hotkeyHintFooter}>
                                {isZh ? "右键顶部图标快速撤回" : "Right-click top icon to undo"}
                            </span>
                            <div className={styles.keyCluster}>
                                <span className={styles.keycapPill}>Ctrl+Z</span>
                                {globalUndo.redoEnabled && <span className={styles.keycapPill}>Ctrl+Y</span>}
                            </div>
                        </div>
                    </div>
                </div>
            )}

            {showCompactToast && (
                <div className={`${styles.toastHost} ${theme}`}>
                    <div className={styles.toastPill}>
                        <img src={GLOW_ICON} className={styles.toastIcon} alt="" />
                        <span className={styles.toastPrefix}>
                            {globalUndo.toastIsRedo
                                ? t("UndoLastAction.ToastRedone", "Redone")
                                : t("UndoLastAction.ToastUndone", "Undone")}
                            :
                        </span>
                        <span className={styles.toastText}>
                            {formatKindLabel(globalUndo.toastKind, t)}
                            {globalUndo.toastLabel ? ` · ${globalUndo.toastLabel}` : ""}
                        </span>
                        {skipReasonText && (
                            <span className={styles.toastSkipTag}>{skipReasonText}</span>
                        )}
                    </div>
                </div>
            )}

            {showStandaloneFloating && (
                <div className={`${styles.floatingHost} ${theme}`}>
                    <div className={styles.floatingCard}>
                        <div className={styles.auroraStrip} aria-hidden="true"><span className={styles.lightRay} /></div>
                        <div className={styles.floatingBody}>
                            {undo.inProgress ? (
                                <React.Fragment>
                                    <div className={styles.floatingHeader}>
                                        <div className={styles.floatingTitleGroup}>
                                            <img src={GLOW_ICON} className={styles.titleSparkle} alt="" />
                                            <span className={styles.floatingTitle}>
                                                {globalUndo.batchUndoTotal > 1
                                                    ? t("UndoLastAction.GlobalUndoBatchProgress", "Batch undo: step {0} / {1}")
                                                          .replace("{0}", String(globalUndo.batchUndoCurrent))
                                                          .replace("{1}", String(globalUndo.batchUndoTotal))
                                                    : `${t("UndoLastAction.GlobalUndoTitle", "Undo Last Action")} · ${formatKindLabel(globalUndo.activeKind, t)}`}
                                            </span>
                                        </div>
                                    </div>
                                    {undo.notice === "UndoWaitingPreview" && (
                                        <div className={styles.floatingSub}>{translateUndoNoticeKey(undo.notice, t)}</div>
                                    )}
                                    <UndoProgressBanner
                                        restoredCount={undo.restoredCount}
                                        skippedCount={undo.skippedCount}
                                        totalCount={undo.totalCount}
                                        whiteGlass={whiteGlass}
                                        undoFx={undoFx}
                                        t={t}
                                    />
                                </React.Fragment>
                            ) : isPaused ? (
                                <React.Fragment>
                                    <div className={styles.floatingHeader}>
                                        <div className={styles.floatingTitleGroup}>
                                            <img src={GLOW_ICON} className={styles.titleSparkle} alt="" />
                                            <span className={styles.floatingTitle}>
                                                {translateUndoNoticeKey(undo.notice || "UndoPaused", t)}
                                            </span>
                                        </div>
                                    </div>
                                    <div className={styles.actionRow}>
                                        <Button
                                            variant="flat"
                                            focusKey={focusDisabledKey}
                                            className={styles.primaryUndoBtn}
                                            onSelect={() => {
                                                if (globalUndo.activeIsRedo) redoLastAction();
                                                else undoLastDelete();
                                            }}
                                        >
                                            <span className={styles.buttonRay} aria-hidden="true" />
                                            <img src={UNDO_ICON} className={styles.actionBtnIcon} alt="" />
                                            <span>{t("UndoLastAction.UndoResumeBtn", "Resume")}</span>
                                        </Button>
                                        <Button
                                            variant="flat"
                                            focusKey={focusDisabledKey}
                                            className={styles.dangerBtn}
                                            onSelect={stopUndo}
                                        >
                                            {t("UndoLastAction.UndoStopBtn", "Stop")}
                                        </Button>
                                    </div>
                                </React.Fragment>
                            ) : (
                                <div className={styles.infoBanner} style={{ marginTop: 0 }}>
                                    <div className={styles.bannerTextCol}>
                                        <div className={styles.bannerMainText}>{translateUndoNoticeKey(undo.finishedNotice, t)}</div>
                                        <div className={styles.floatingSub}>{finishedSummary}</div>
                                        {canFocusIssue && (
                                            <Button variant="flat" focusKey={focusDisabledKey} className={styles.dismissSmallBtn} onSelect={focusRestoreIssue}>
                                                {t("UndoLastAction.FocusIssue", "Locate first unconfirmed target")}
                                            </Button>
                                        )}
                                    </div>
                                    <Button
                                        variant="flat"
                                        focusKey={focusDisabledKey}
                                        className={styles.dismissSmallBtn}
                                        onSelect={dismissUndoNotice}
                                    >
                                        {t("UndoLastAction.UndoDismissBtn", "Dismiss")}
                                    </Button>
                                </div>
                            )}
                        </div>
                    </div>
                </div>
            )}
        </React.Fragment>
    );
}
