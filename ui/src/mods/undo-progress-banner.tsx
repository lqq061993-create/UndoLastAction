import React from "react";
import { Button } from "cs2/ui";
import { cancelUndo, stopUndo } from "./bindings";
import { focusDisabledKey } from "./focus";
import styles from "./undo-progress-banner.module.scss";

export function UndoProgressBanner(props: {
    restoredCount: number;
    skippedCount: number;
    totalCount: number;
    undoFx: boolean;
    whiteGlass: boolean;
    t: (id: string, fallback: string) => string;
}): JSX.Element {
    const { restoredCount, skippedCount, totalCount, undoFx, t } = props;
    const processedCount = restoredCount + skippedCount;
    const pct = totalCount > 0 ? Math.min(100, Math.max(0, Math.round((processedCount / totalCount) * 100))) : 0;

    return (
        <div className={`${styles.undoProgressBox} ${props.whiteGlass ? styles.frostProgress : ""}`}>
            <div className={styles.undoProgressTop}>
                <div className={styles.summaryLeft}>
                    <span className={styles.undoProgressLabel}>
                        {t("UndoLastAction.UndoProgressLabel", "Creation requests submitted")}: {restoredCount}/{totalCount}
                    </span>
                    <span className={styles.undoProgressPct}>{pct}%</span>
                </div>
                <div className={styles.undoProgressActions}>
                    <Button
                        variant="flat"
                        focusKey={focusDisabledKey}
                        className={styles.undoPauseBtn}
                        onSelect={cancelUndo}
                    >
                        {t("UndoLastAction.UndoPauseBtn", "Pause")}
                    </Button>
                    <Button
                        variant="flat"
                        focusKey={focusDisabledKey}
                        className={styles.undoStopBtn}
                        onSelect={stopUndo}
                    >
                        {t("UndoLastAction.UndoStopBtn", "Stop")}
                    </Button>
                </div>
            </div>
            {skippedCount > 0 && (
                <div className={styles.undoSkippedNote}>
                    {t("UndoLastAction.UndoSkippedLabel", "Skipped")}: {skippedCount} ({processedCount}/{totalCount})
                </div>
            )}
            <div className={styles.undoProgressTrack} role="progressbar"
                aria-label={t("UndoLastAction.UndoProgressLabel", "Creation requests submitted")}
                aria-valuemin={0} aria-valuemax={100} aria-valuenow={pct}>
                <div className={undoFx ? styles.undoProgressFill : styles.undoProgressFillPlain}
                    style={{ width: `${pct}%` }} />
            </div>
        </div>
    );
}
