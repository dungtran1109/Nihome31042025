import api from "@/lib/api";
import { adminApi } from "@/services/adminApi";
import { formatDate } from "@/lib/displaySettings";

interface RecordBase {
  id: number;
  operationalProjectId: number;
  operationalProjectCode?: string | null;
  operationalProjectName?: string | null;
  designProjectId?: number | null;
  status: string;
}
export interface CmRow extends RecordBase {
  code: string;
  title?: string | null;
}
interface Page<T> {
  items: T[];
  total: number;
}
function normalize<T extends RecordBase>(
  data: Page<T>,
  describe: (item: T) => [string, string],
): Page<CmRow> {
  return {
    total: data.total,
    items: data.items.map((item) => {
      const [code, title] = describe(item);
      return {
        id: item.id,
        operationalProjectId: item.operationalProjectId,
        operationalProjectName: item.operationalProjectName,
        operationalProjectCode: item.operationalProjectCode,
        designProjectId: item.designProjectId,
        status: item.status,
        code,
        title,
      };
    }),
  };
}

export async function listCmRecords(
  section: string,
  params: { page: number; pageSize: number; search: string },
  lang: string,
): Promise<Page<CmRow>> {
  switch (section) {
    case "tasks":
      return normalize((await adminApi.listConstructionTasks(params)).data, (x) => [
        x.taskCode,
        x.name,
      ]);
    case "diary":
      return normalize((await adminApi.listSiteDiaries(params)).data, (x) => [
        formatDate(x.diaryDate, lang),
        x.workPerformed,
      ]);
    case "punchlist":
      return normalize((await adminApi.listPunchItems(params)).data, (x) => [x.punchCode, x.title]);
    case "acceptance":
      return normalize((await adminApi.listAcceptanceRecords(params)).data, (x) => [
        x.acceptanceCode,
        x.title,
      ]);
    case "asbuilt":
      return normalize((await adminApi.listAsBuiltDocuments(params)).data, (x) => [
        x.documentCode,
        x.title,
      ]);
    case "handover":
      return normalize((await adminApi.listHandoverRecords(params)).data, (x) => [
        x.handoverCode,
        x.title,
      ]);
    default:
      return (await api.get<Page<CmRow>>("/construction/overview/" + section, { params })).data;
  }
}
