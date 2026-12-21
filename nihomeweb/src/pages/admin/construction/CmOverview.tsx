import { useEffect, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { useQuery } from "@tanstack/react-query";
import { ArrowUpRight, Search, X } from "lucide-react";
import { ListPagination } from "@/components/admin/ListPagination";
import { PageEmpty, PageError, PageLoading } from "@/components/PageState";
import { Input } from "@/components/ui/input";
import { Tabs, TabsTrigger, TabsContent } from "@/components/ui/tabs";
import { ScrollableTabsList } from "@/components/ui/scrollable-tabs-list";
import { useI18n } from "@/lib/i18n";
import { useUiError } from "@/hooks/useUiError";
import { listCmRecords, type CmRow } from "@/services/admin/cmOverviewApi";
import type { CmArea } from "./CmAreaPage";

import { ConstructionStatusBadge } from "./constructionUi";
import {
  REVIEW_STATUS_TONE,
  QA_QC_STATUS_TONE,
  ACCEPTANCE_STATUS_TONE,
  PUNCH_STATUS_TONE,
  HSE_STATUS_TONE,
  ASBUILT_STATUS_TONE,
  TASK_STATUS_TONE,
  HANDOVER_STATUS_TONE,
  DIARY_STATUS_TONE,
  type StatusTone,
} from "./constructionStatus";

const tones: Record<string, Record<string, StatusTone>> = {
  plan: { Published: "success", PendingApproval: "info", Rejected: "danger" },
  tasks: TASK_STATUS_TONE,
  diary: DIARY_STATUS_TONE,
  resources: REVIEW_STATUS_TONE,
  qs: REVIEW_STATUS_TONE,
  dossiers: QA_QC_STATUS_TONE,
  punchlist: PUNCH_STATUS_TONE,
  acceptance: ACCEPTANCE_STATUS_TONE,
  asbuilt: ASBUILT_STATUS_TONE,
  handover: HANDOVER_STATUS_TONE,
  safety: HSE_STATUS_TONE,
  contracts: { Signed: "success", Active: "success", Completed: "success", Cancelled: "danger" },
};

const namespaces: Record<string, string> = {
  plan: "cmSchedule",
  tasks: "constructionTasks",
  diary: "siteDiary",
  resources: "construction",
  qs: "construction",
  dossiers: "construction.qaQc",
  punchlist: "punch",
  acceptance: "acceptance",
  asbuilt: "asbuilt",
  handover: "handover",
  safety: "hse",
  contracts: "contracts",
};

function projectUrl(section: string, row: CmRow) {
  const next = new URLSearchParams({ projectId: String(row.operationalProjectId) });
  if (section !== "safety" && section !== "contracts") next.set("tab", section);
  if (row.designProjectId) next.set("designProjectId", String(row.designProjectId));
  if (section === "tasks") next.set("taskId", String(row.id));
  if (section === "safety") next.set("violationId", String(row.id));
  return "?" + next.toString();
}

export function CmOverview({
  area,
  tabs,
}: {
  area: CmArea;
  tabs: { value: string; label: string }[];
}) {
  const { t } = useI18n();
  const [params, setParams] = useSearchParams();
  if (area === "contracts" || area === "safety") return <Records key={area} section={area} />;
  const active = tabs.find((tab) => tab.value === params.get("tab"))?.value ?? tabs[0]?.value;
  if (!active) return null;
  return (
    <Tabs value={active} onValueChange={(tab) => setParams({ tab })} className="min-w-0 space-y-4">
      <ScrollableTabsList previousLabel={t("common.prev")} nextLabel={t("common.next")}>
        {tabs.map((tab) => (
          <TabsTrigger key={tab.value} value={tab.value}>
            {tab.label}
          </TabsTrigger>
        ))}
      </ScrollableTabsList>
      <TabsContent value={active}>
        <Records key={active} section={active} />
      </TabsContent>
    </Tabs>
  );
}

function Records({ section }: { section: string }) {
  const { t, lang } = useI18n();
  const uiError = useUiError();
  const [input, setInput] = useState("");
  const [params, setParams] = useState({ page: 1, pageSize: 20, search: "" });
  useEffect(() => {
    const search = input.trim();
    if (search === params.search) return;
    const timer = setTimeout(() => setParams((p) => ({ ...p, page: 1, search })), 300);
    return () => clearTimeout(timer);
  }, [input, params.search]);
  const { data, isLoading, error, refetch } = useQuery({
    queryKey: ["cm-overview", section, params, lang],
    queryFn: () => listCmRecords(section, params, lang),
    retry: false,
    gcTime: 0,
  });
  return (
    <section className="erp-surface min-w-0 rounded-xl border bg-card" data-testid="cm-overview">
      <div className="flex flex-wrap items-center justify-between gap-3 border-b p-4">
        <div className="relative min-w-0 flex-1 sm:max-w-md">
          <Search aria-hidden className="absolute left-3 top-3 size-4 text-muted-foreground" />
          <Input
            type="text"
            aria-label={t("common.search")}
            placeholder={t("common.search")}
            className="h-10 px-9"
            value={input}
            onChange={(e) => setInput(e.target.value)}
          />
          {input && (
            <button
              type="button"
              aria-label={t("common.clearSearch")}
              onClick={() => setInput("")}
              className="absolute right-0 top-0 grid size-10 place-items-center"
            >
              <X className="size-4" />
            </button>
          )}
        </div>
        <label className="flex items-center gap-2 text-xs text-muted-foreground">
          <span className="hidden sm:inline">{t("cmOverview.size")}</span>
          <select
            className="h-10 rounded-md border bg-background px-2 text-sm"
            aria-label={t("cmOverview.size")}
            value={params.pageSize}
            onChange={(e) => setParams({ ...params, pageSize: Number(e.target.value), page: 1 })}
          >
            {[5, 10, 20, 50, 100].map((n) => (
              <option key={n}>{n}</option>
            ))}
          </select>
        </label>
      </div>
      {isLoading ? (
        <PageLoading />
      ) : error ? (
        <PageError
          message={uiError(error, t("construction.common.projectsLoadError"))}
          onRetry={() => void refetch()}
        />
      ) : (
        data && (
          <>
            {data.items.length === 0 ? (
              <PageEmpty message={t(params.search ? "cmOverview.none" : "cmOverview.empty")} />
            ) : (
              <>
                <div className="hidden grid-cols-[minmax(0,3fr)_minmax(0,4fr)_minmax(9rem,2fr)_1rem] gap-5 border-b bg-muted/40 px-5 py-3 text-xs font-medium text-muted-foreground md:grid">
                  <span>{t("construction.common.operationalProject")}</span>
                  <span>{t("cmOverview.record")}</span>
                  <span>{t("common.status")}</span>
                </div>
                <ul className="divide-y">
                  {data.items.map((row) => {
                    const status = ["acceptance", "asbuilt", "handover"].includes(section)
                      ? row.status.toLowerCase()
                      : row.status;
                    return (
                      <li key={row.id}>
                        <Link
                          to={projectUrl(section, row)}
                          className="group grid grid-cols-[minmax(0,1fr)_auto] items-center gap-2 px-4 py-4 text-sm hover:bg-muted/40 focus-visible:ring-2 focus-visible:ring-inset focus-visible:ring-ring md:grid-cols-[minmax(0,3fr)_minmax(0,4fr)_minmax(9rem,2fr)_1rem] md:gap-5 md:px-5"
                        >
                          <div className="min-w-0 break-words">
                            <span className="font-semibold text-foreground group-hover:text-primary">
                              {row.operationalProjectCode || "#" + row.operationalProjectId}
                            </span>
                            <p className="mt-0.5 text-muted-foreground">
                              {row.operationalProjectName}
                            </p>
                          </div>
                          <div className="col-span-2 min-w-0 break-words md:col-span-1">
                            <span className="font-medium">
                              {section === "plan" ? t("cmSchedule.version") + " " : ""}
                              {row.code}
                            </span>
                            <p className="mt-0.5 line-clamp-2 text-muted-foreground">{row.title}</p>
                          </div>
                          <ConstructionStatusBadge
                            className="w-fit"
                            tone={tones[section]?.[row.status] ?? "muted"}
                          >
                            {t(namespaces[section] + ".status." + status)}
                          </ConstructionStatusBadge>
                          <span className="col-start-2 row-start-1 text-muted-foreground group-hover:text-primary md:col-auto md:row-auto">
                            <ArrowUpRight aria-hidden className="size-4" />
                            <span className="sr-only">{t("cmOverview.open")}</span>
                          </span>
                        </Link>
                      </li>
                    );
                  })}
                </ul>
              </>
            )}
            <div className="border-t p-4">
              <ListPagination
                {...params}
                total={data.total}
                onPageChange={(page) => setParams((p) => ({ ...p, page }))}
              />
            </div>
          </>
        )
      )}
    </section>
  );
}
