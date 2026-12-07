import React, { useState, useMemo, useCallback, useEffect } from "react";
import { Button, ConfirmationDialog, Panel, Portal, Tooltip } from "cs2/ui";
import { bindValue, trigger, useValue } from "cs2/api";
import { useLocalization } from "cs2/l10n";
import mod from "mod.json";
import { VehicleAsset, filteredAssetIds } from "../model";
import { FavoriteIcon } from "./FavoriteIcon";
import { ActionBar } from "./ActionBar";
import { AssetList } from "./AssetList";
import { AssetSearch } from "./AssetSearch";
import { PanelHeader } from "./PanelHeader";
import { TargetSelector } from "./TargetSelector";
import { icons } from "../assets";
import { SegmentedSelector } from "./SegmentedSelector";
import { FeatureBoundary } from "./FeatureBoundary";
import { Enhancements } from "./Enhancements";
import styles from "../route-filter.module.scss";

type Props = {
  resetCompleted: number;
  buildId: string;
  configurationEditable: boolean;
  entryCount: number;
  enabledEntryCount: number;
  entriesSupported: boolean;
  showEntryDirections: boolean;
  targetMode: number;
  selectedTargetKind: number;
  selectedCount: number;
  assetCount: number;
  roots: VehicleAsset[];
  childrenByParent: Map<number, VehicleAsset[]>;
  selected: Set<number>;
  expanded: Set<number>;
  search: string;
  labels: Record<string, string>;
  onClose: () => void;
  onTargetModeChange: (mode: number) => void;
  onCancelTarget: () => void;
  onSearchChange: (value: string) => void;
  onToggleAsset: (asset: VehicleAsset, hasChildren: boolean) => void;
  onExpandAsset: (id: number) => void;
  onAllowAll: () => void;
  onForbidAll: () => void;
  onApply: () => void;
  onClear: () => void;
  onRefresh: () => void;
  onPointerEnter: () => void;
  onPointerLeave: () => void;
};

const feedback$ = bindValue<string>(mod.id,"libraryFeedback","");
const recentRevision$ = bindValue<number>(mod.id,"recentRevision",0);
const favorites$ = bindValue<string>(mod.id, "favoriteAssetIds", "");
const recent$ = bindValue<string>(mod.id, "recentAssetIds", "");
const clipboard$ = bindValue<boolean>(mod.id, "hasAssetClipboard", false);

export const RouteFilterPanel = (props: Props) => {
  const feedback=useValue(feedback$),recentRevision=useValue(recentRevision$);
  const favoritesRaw = useValue(favorites$), recentRaw = useValue(recent$), hasClipboard = useValue(clipboard$);
  const favorites = useMemo(() => new Set(favoritesRaw.split(",").filter(Boolean).map(Number)), [favoritesRaw]);
  const recent = useMemo(() => recentRaw.split(",").filter(Boolean).map(Number), [recentRaw]);
  const [view, setView] = useState("all");
  const [confirmReset, setConfirmReset] = useState(false);
  const [utilityPopup,setUtilityPopup] = useState("");
  const [appearanceActive,setAppearanceActive] = useState(false);
  useEffect(()=>{ console.info(`[RouteFilter.Recent.UI] revision=${recentRevision} ids=${recentRaw}`); },[recentRevision,recentRaw]);
  const openUtility = useCallback((value: string) => { setUtilityPopup(value); },[]);
  useEffect(() => { trigger(mod.id,"setUiPointerArea","dialog",confirmReset); return () => trigger(mod.id,"setUiPointerArea","dialog",false); },[confirmReset]);
  const { translate } = useLocalization();
  const tr = (key: string, fallback: string) => String(translate(key) ?? fallback);
  const targetReady = props.selectedTargetKind !== 0;
  useEffect(() => { if (appearanceActive) props.onPointerLeave(); },[appearanceActive]);
  const visible = useMemo(() => {
    const matches = (id: number) => view === "all" || (view === "favorites" ? favorites.has(id) : recent.includes(id));
    const children = new Map<number, VehicleAsset[]>();
    for (const [id, items] of props.childrenByParent) children.set(id, items.filter(item => matches(item.id)));
    const roots = props.roots.filter(item => matches(item.id) || (children.get(item.id)?.length ?? 0) > 0);
    if (view === "recent") {
      const rank=(item: VehicleAsset)=>Math.min(...[item.id,...(children.get(item.id)??[]).map(child=>child.id)].map(id=>{ const index=recent.indexOf(id); return index<0?Infinity:index; }));
      roots.sort((a,b)=>rank(a)-rank(b));
      for(const items of children.values()) items.sort((a,b)=>recent.indexOf(a.id)-recent.indexOf(b.id));
    }
    return { roots, children, matches };
  }, [props.roots, props.childrenByParent, view, favorites, recent]);
  const bulk = (forbidden: boolean) => {
    const ids = filteredAssetIds(visible.roots, visible.children, props.search.trim().toLocaleLowerCase()).filter(visible.matches);
    trigger(mod.id, "setFilteredAssetSelection", ids.join(","), forbidden);
  };
  return <Portal>
    <Panel id="routefilter-panel" data-build-id={props.buildId} className={styles.panel} contentClassName={styles.panelContent} onMouseEnter={props.onPointerEnter} onMouseLeave={props.onPointerLeave}>
      <PanelHeader onTools={() => openUtility(utilityPopup === "Tools" ? "" : "Tools")} toolsLabel={tr("RouteFilter.UI.Tools","Tools")} title={props.labels.title} version={mod.version} buildId={props.buildId} closeLabel={props.labels.close} onClose={props.onClose} />
      {!props.configurationEditable && <div className={styles.resetStatus} role="status">{tr("RouteFilter.UI.PersistenceLocked", "Save data is incompatible or damaged. Editing is locked; Reset removes RouteFilter configuration.")}</div>}
      <TargetSelector mode={props.targetMode} nodeLabel={props.labels.node} segmentLabel={props.labels.segment} status={props.labels.targetStatus} targetReady={targetReady} onModeChange={props.onTargetModeChange} />
      {props.showEntryDirections && <div>
        <div className={styles.directionSummary}>
          <Tooltip tooltip={tr("RouteFilter.UI.EntryDirectionsHint", "Click a lane bar, then Apply. Lanes sharing a pathfinding connection are selected together.")}>
            <span>{tr("RouteFilter.UI.EntryDirections", "Entry lanes")} {props.entriesSupported ? `${props.enabledEntryCount} / ${props.entryCount}` : tr("RouteFilter.UI.EntryDirectionsUnavailable", "Individual selection unavailable")}</span>
          </Tooltip>
          <Button variant="flat" disabled={!props.configurationEditable} onSelect={() => trigger(mod.id, "allEntryDirections")}>
            {tr("RouteFilter.UI.AllEntries", "All entry lanes")}
          </Button>
        </div>
        {props.entriesSupported && <div className={styles.directionHint}>{tr("RouteFilter.UI.EntryLaneMapHint", "Click a lane bar on the road, then Apply.")}</div>}
      </div>
      }
      {feedback && <div className={styles.workflowStatus} role="status">{tr(`RouteFilter.UI.Feedback.${feedback.split("|")[0]}`,feedback.split("|")[0]).replace("{count}",feedback.split("|")[1]??"0")}</div>}
      <div className={styles.listHeading}>
        <div><strong>{props.labels.assetTitle}</strong></div>
        <small>{props.selectedCount} / {props.assetCount}</small>
      </div>
      <AssetSearch value={props.search} placeholder={props.labels.search} onChange={props.onSearchChange} />
      <div className={styles.libraryFilter}>
        <SegmentedSelector value={view} label={tr("RouteFilter.UI.LibraryAll","Library")} options={[{id:"all",label:tr("RouteFilter.UI.LibraryAll","All")},{id:"favorites",label:<><FavoriteIcon filled/> {tr("RouteFilter.UI.LibraryFavorites","Favorites")}</>},{id:"recent",label:tr("RouteFilter.UI.LibraryRecent","Recent")}]} onChange={setView} />
      </div>
      <AssetList favorites={favorites} onFavorite={id => trigger(mod.id, "toggleFavoriteAsset", id)} favoriteLabel={tr("RouteFilter.UI.LibraryFavoriteToggle", "Toggle favorite")} roots={visible.roots} childrenByParent={visible.children} selected={props.selected} expanded={props.expanded} searchTerm={props.search.trim().toLocaleLowerCase()} emptyLabel={props.labels.empty} trailerLabel={props.labels.trailer} expandLabel={props.labels.expand} collapseLabel={props.labels.collapse} roadGroupLabel={props.labels.roadGroup} railGroupLabel={props.labels.railGroup} selectionScope={visible.matches} editable={props.configurationEditable} onToggle={props.onToggleAsset} onExpand={props.onExpandAsset} />
      <ActionBar targetMode={props.targetMode} editable={props.configurationEditable} copyLabel={tr("RouteFilter.UI.Copy","Copy")} pasteLabel={tr("RouteFilter.UI.Paste","Paste")} copyReady={targetReady} pasteReady={targetReady && hasClipboard && props.configurationEditable} onCopy={()=>trigger(mod.id,"copyAssetRestriction")} onPaste={()=>trigger(mod.id,"pasteAssetRestriction")} allowAllLabel={props.labels.allowAll} forbidAllLabel={props.labels.forbidAll} applyLabel={props.labels.apply} clearLabel={props.labels.clear} refreshLabel={props.labels.refresh} targetReady={targetReady && props.configurationEditable} onAllowAll={() => bulk(false)} onForbidAll={() => bulk(true)} onApply={props.onApply} onClear={props.onClear} onRefresh={props.onRefresh} />

      <div className={styles.utilityFooter}>
        <Tooltip tooltip={props.buildId}><span className={styles.buildLabel}>{props.buildId.split("-").slice(-4).join("-")}</span></Tooltip>
        <Button variant="flat" className={styles.utilityAction} onSelect={()=>setConfirmReset(true)}><img className={styles.utilityIcon} src={icons.reset} alt="" />{tr("RouteFilter.UI.Reset","Reset RouteFilter")}</Button>
      </div>
      {props.resetCompleted > 0 && <div className={styles.resetStatus} role="status">{tr("RouteFilter.UI.ResetCompleted", "Reset completed. Unknown lane and path state was left unchanged.")}</div>}
    </Panel>
    <FeatureBoundary onDismiss={()=>{openUtility("");setAppearanceActive(false);}}><Enhancements onAppearance={setAppearanceActive} targetMode={props.targetMode} editable={props.configurationEditable} popup={utilityPopup} onPopup={openUtility} reset={props.resetCompleted} targetReady={targetReady} hasClipboard={hasClipboard} onReset={() => { openUtility(""); setConfirmReset(true); }} /></FeatureBoundary>
    {confirmReset && <ConfirmationDialog
      title={tr("RouteFilter.UI.Reset", "Reset RouteFilter")}
      message={tr("RouteFilter.Settings.ResetConfirmation", "This removes all RouteFilter restrictions and safely identifiable runtime state. This cannot be undone. State with uncertain ownership is not modified.")}
      confirm={tr("RouteFilter.UI.ConfirmReset", "Confirm reset")}
      cancel={tr("RouteFilter.UI.Cancel", "Cancel")}
      onConfirm={() => { setConfirmReset(false); trigger(mod.id, "resetRouteFilterConfirmed"); }}
      onCancel={() => setConfirmReset(false)}
    />}
  </Portal>;
};
