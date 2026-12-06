import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ExternalLink } from "lucide-react";
import { useState } from "react";
import type { TFunction } from "i18next";
import { useTranslation } from "react-i18next";
import { api, call } from "@/api/client";
import { capabilityVariant, channelHome, isRtl, jobPostsQuery, postStatusVariant, type Channel, type ChannelStatus, type JobPostView } from "@/api/social";
import { Field } from "@/components/field";
import { Alert } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Input, Select, Textarea } from "@/components/ui/input";
import { HelpButton } from "@/help/help-button";
import { formatDateTime } from "@/lib/forms";

/** The job page's Publish tab (doc 07 §2): Recruiters and Admins. */
export function JobPublish({ jobId }: { jobId: string }) {
  const { t } = useTranslation();
  const posts = useQuery(jobPostsQuery(jobId));
  const data = posts.data;
  if (posts.isPending) return <p className="text-sm text-muted-foreground">{t("common.loading")}</p>;
  if (posts.isError || !data) return <Alert>{posts.error?.message}</Alert>;
  return (
    <div className="flex flex-col gap-6">
      <p className="flex items-center gap-1 text-sm text-muted-foreground">
        {t("jobs.publish.intro")} <HelpButton topic="job.publish" label={t("jobs.tabs.publish")} />
      </p>
      {!data.jobOpen && <Alert variant="info">{t("jobs.publish.notOpen")}</Alert>}
      <div className="flex flex-wrap items-center gap-3 text-sm">
        {data.channels.map((c) => (
          <span key={c.channel} className="flex items-center gap-1.5">
            {t(`admin.social.channel.${c.channel}`)}
            <Badge variant={capabilityVariant(c.capability)}>{t(`jobs.publish.capability.${c.capability}`)}</Badge>
          </span>
        ))}
        <HelpButton topic="job.publishChannels" label={t("jobs.publish.channels")} />
      </div>
      <NewPost jobId={jobId} languages={data.languages} />
      {data.posts.length === 0 && <p className="text-sm text-muted-foreground">{t("jobs.publish.none")}</p>}
      {data.posts.map((p) => (
        <PostCard key={p.id} jobId={jobId} jobCode={data.jobCode} jobOpen={data.jobOpen} post={p} channel={data.channels.find((c) => c.channel === p.channel)!} />
      ))}
    </div>
  );
}

function useRefresh(jobId: string) {
  const queryClient = useQueryClient();
  return () => queryClient.invalidateQueries({ queryKey: ["jobs", "posts", jobId] });
}

function NewPost({ jobId, languages }: { jobId: string; languages: string[] }) {
  const { t } = useTranslation();
  const refresh = useRefresh(jobId);
  const [channel, setChannel] = useState<Channel>("facebook");
  const [language, setLanguage] = useState(languages[0] ?? "en");
  const create = useMutation({
    mutationFn: () => call(() => api.POST("/api/jobs/{jobId}/posts", { params: { path: { jobId } }, body: { channel, language } })),
    onSuccess: () => void refresh(),
  });
  return (
    <Card>
      <CardHeader>
        <CardTitle>{t("jobs.publish.new")}</CardTitle>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {create.isError && <Alert>{create.error.message}</Alert>}
        <div className="flex flex-wrap items-end gap-4">
          <Field help="job.postChannel" label={t("jobs.publish.channel")}>
            <Select value={channel} onChange={(e) => setChannel(e.target.value as Channel)} data-testid="post-channel">
              <option value="facebook">{t("admin.social.channel.facebook")}</option>
              <option value="linkedin">{t("admin.social.channel.linkedin")}</option>
            </Select>
          </Field>
          <Field help="job.postLanguage" label={t("jobs.publish.language")}>
            <Select value={language} onChange={(e) => setLanguage(e.target.value)} data-testid="post-language">
              {languages.map((l) => (
                <option key={l} value={l}>
                  {t(`jobs.publish.languages.${l}`)}
                </option>
              ))}
            </Select>
          </Field>
          <Button disabled={create.isPending} onClick={() => create.mutate()} data-testid="post-create">
            {t("jobs.publish.create")}
          </Button>
        </div>
        <p className="text-xs text-muted-foreground">{t("jobs.publish.createHint")}</p>
      </CardContent>
    </Card>
  );
}

function PostCard({ jobId, jobCode, jobOpen, post: p, channel }: { jobId: string; jobCode: string; jobOpen: boolean; post: JobPostView; channel: ChannelStatus }) {
  const { t } = useTranslation();
  const refresh = useRefresh(jobId);
  const [text, setText] = useState(p.content);
  const [baseText, setBaseText] = useState(p.content);
  const [error, setError] = useState<string | null>(null);
  const [at, setAt] = useState("");
  const [url, setUrl] = useState("");
  const [copied, setCopied] = useState(false);
  // New text from the Worker replaces the editor's, unless the person has unsaved edits.
  if (p.content !== baseText) {
    if (text === baseText) setText(p.content);
    setBaseText(p.content);
  }
  const path = { params: { path: { jobId, postId: p.id } } };
  const act = (fn: () => Promise<unknown>) => ({
    mutationFn: fn,
    onMutate: () => setError(null),
    onSuccess: () => void refresh(),
    onError: (e: Error) => setError(e.message),
  });
  const save = useMutation(act(() => call(() => api.PUT("/api/jobs/{jobId}/posts/{postId}", { ...path, body: { content: text } }))));
  const regenText = useMutation(act(() => call(() => api.POST("/api/jobs/{jobId}/posts/{postId}/regenerate-text", path))));
  const regenImage = useMutation(act(() => call(() => api.POST("/api/jobs/{jobId}/posts/{postId}/regenerate-image", path))));
  const publish = useMutation(act(() => call(() => api.POST("/api/jobs/{jobId}/posts/{postId}/publish", path))));
  const schedule = useMutation(act(() => call(() => api.POST("/api/jobs/{jobId}/posts/{postId}/schedule", { ...path, body: { at: new Date(at).toISOString() } }))));
  const cancel = useMutation(act(() => call(() => api.POST("/api/jobs/{jobId}/posts/{postId}/cancel", path))));
  const mark = useMutation(act(() => call(() => api.POST("/api/jobs/{jobId}/posts/{postId}/mark-posted", { ...path, body: { url } }))));
  const remove = useMutation(act(() => call(() => api.DELETE("/api/jobs/{jobId}/posts/{postId}", path))));

  const editable = p.status === "Draft" || p.status === "Failed";
  const dirty = text !== p.content;
  const auto = channel.capability === "Api";
  const working = p.textStatus === "Pending";
  const ready = !dirty && !working && p.imageStatus !== "Pending" && p.problem === null && jobOpen;
  const channelName = t(`admin.social.channel.${p.channel}`);

  return (
    <Card data-testid="job-post" data-status={p.status}>
      <CardHeader>
        <div className="flex flex-wrap items-center justify-between gap-2">
          <CardTitle className="flex items-center gap-2">
            {channelName} · {t(`jobs.publish.languages.${p.language}`)}
            {p.kind === "Filled" && <Badge variant="neutral">{t("jobs.publish.filled")}</Badge>}
          </CardTitle>
          <div className="flex items-center gap-2">
            <HelpButton topic="job.postStatus" label={t("jobs.publish.statusLabel")} />
            <Badge variant={postStatusVariant(p.status)} data-testid="post-status">
              {t(`jobs.publish.status.${p.status}`)}
            </Badge>
          </div>
        </div>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        {error && <Alert>{error}</Alert>}
        {p.error && <Alert>{p.error}</Alert>}
        <div className="grid gap-4 lg:grid-cols-[3fr_2fr]">
          <div className="flex flex-col gap-2">
            <Field help="job.postText" label={t("jobs.publish.text")} hint={whoWrote(t, p)}>
              <Textarea
                rows={10}
                dir={isRtl(p.language) ? "rtl" : "ltr"}
                lang={p.language}
                value={working ? t("jobs.publish.writing") : text}
                disabled={!editable || working}
                onChange={(e) => setText(e.target.value)}
                data-testid="post-text"
              />
            </Field>
            <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
              <span className={text.length > Number(channel.maxChars) ? "text-danger" : "text-muted-foreground"} data-testid="post-counter">
                {t("jobs.publish.counter", { count: text.length, max: channel.maxChars })}
              </span>
              {!text.toUpperCase().includes(jobCode.toUpperCase()) && !working && (
                <span className="text-danger" data-testid="post-missing-code">
                  {t("jobs.publish.missingCode", { code: jobCode })}
                </span>
              )}
            </div>
            {!dirty && p.problem && !working && <Alert data-testid="post-problem">{p.problem}</Alert>}
            {editable && (
              <div className="flex flex-wrap gap-2">
                <Button size="sm" variant="outline" disabled={!dirty || save.isPending} onClick={() => save.mutate()} data-testid="post-save">
                  {t("jobs.publish.saveText")}
                </Button>
                <Button size="sm" variant="outline" disabled={working || regenText.isPending} onClick={() => regenText.mutate()}>
                  {t("jobs.publish.rewrite")}
                </Button>
                <HelpButton topic="job.postRewrite" label={t("jobs.publish.rewrite")} />
              </div>
            )}
          </div>
          <div className="flex flex-col gap-2">
            <div className="flex items-center gap-1 text-sm font-medium">
              {t("jobs.publish.card")} <HelpButton topic="job.postCard" label={t("jobs.publish.card")} />
            </div>
            {p.imageUrl ? (
              <img src={p.imageUrl} alt={t("jobs.publish.cardAlt", { code: jobCode })} className="w-full rounded-md border border-border" data-testid="post-image" />
            ) : (
              <p className="text-sm text-muted-foreground">
                {p.imageStatus === "Pending" ? t("jobs.publish.drawing") : p.imageStatus === "Failed" ? t("jobs.publish.drawFailed") : t("jobs.publish.noCard")}
              </p>
            )}
            {editable && p.kind === "Opening" && (
              <div>
                <Button size="sm" variant="outline" disabled={p.imageStatus === "Pending" || regenImage.isPending} onClick={() => regenImage.mutate()}>
                  {t("jobs.publish.redraw")}
                </Button>
              </div>
            )}
          </div>
        </div>

        {p.status === "ManualPending" && (
          <ManualSteps
            jobId={jobId}
            post={p}
            channel={channel}
            copied={copied}
            onCopy={() => void navigator.clipboard.writeText(p.content).then(() => setCopied(true))}
            url={url}
            setUrl={setUrl}
            onMark={() => mark.mutate()}
            marking={mark.isPending}
          />
        )}
        {p.status === "Published" && (
          <p className="flex flex-wrap items-center gap-2 text-sm">
            {t("jobs.publish.publishedAt", { at: formatDateTime(p.publishedAt) })}
            {p.externalUrl && (
              <a href={p.externalUrl} target="_blank" rel="noopener noreferrer" className="inline-flex items-center gap-1 underline" data-testid="post-link">
                {t("jobs.publish.view", { channel: channelName })} <ExternalLink className="size-3.5" aria-hidden />
              </a>
            )}
          </p>
        )}
        {p.status === "Scheduled" && <p className="text-sm">{t("jobs.publish.scheduledFor", { at: formatDateTime(p.scheduledAt) })}</p>}
        {p.status === "Publishing" && <p className="text-sm text-muted-foreground">{t("jobs.publish.publishing")}</p>}

        <div className="flex flex-wrap items-end gap-2">
          {editable && (
            <>
              <Button size="sm" disabled={!ready || publish.isPending} onClick={() => publish.mutate()} data-testid="post-publish">
                {auto ? (p.status === "Failed" ? t("jobs.publish.retry") : t("jobs.publish.publishNow")) : t("jobs.publish.postByHand")}
              </Button>
              <HelpButton topic="job.postPublish" label={t("jobs.publish.publishNow")} />
            </>
          )}
          {editable && auto && (
            <>
              <Field help="job.postSchedule" label={t("jobs.publish.scheduleAt")}>
                <Input type="datetime-local" value={at} onChange={(e) => setAt(e.target.value)} />
              </Field>
              <Button size="sm" variant="outline" disabled={!ready || !at || schedule.isPending} onClick={() => schedule.mutate()}>
                {t("jobs.publish.schedule")}
              </Button>
            </>
          )}
          {(p.status === "Scheduled" || p.status === "ManualPending") && (
            <Button size="sm" variant="outline" disabled={cancel.isPending} onClick={() => cancel.mutate()}>
              {t("jobs.publish.cancel")}
            </Button>
          )}
          {(editable || p.status === "ManualPending") && (
            <Button size="sm" variant="ghost" disabled={remove.isPending} onClick={() => remove.mutate()}>
              {t("jobs.publish.delete")}
            </Button>
          )}
        </div>
      </CardContent>
    </Card>
  );
}

function ManualSteps(props: {
  jobId: string;
  post: JobPostView;
  channel: ChannelStatus;
  copied: boolean;
  onCopy: () => void;
  url: string;
  setUrl: (v: string) => void;
  onMark: () => void;
  marking: boolean;
}) {
  const { t } = useTranslation();
  const { post: p, channel } = props;
  const name = t(`admin.social.channel.${p.channel}`);
  return (
    <div className="flex flex-col gap-3 rounded-md border border-border p-3 text-sm" data-testid="manual-steps">
      <div className="flex items-center gap-1 font-medium">
        {t("jobs.publish.manualTitle", { channel: name })} <HelpButton topic="job.postManual" label={t("jobs.publish.manualTitle", { channel: name })} />
      </div>
      <ol className="flex list-decimal flex-col gap-2 ps-5">
        <li>
          <Button size="sm" variant="outline" onClick={props.onCopy} data-testid="manual-copy">
            {t("jobs.publish.copyText")}
          </Button>{" "}
          {props.copied && <span className="text-xs text-muted-foreground">{t("admin.social.copied")}</span>}
        </li>
        {p.imageUrl && (
          <li>
            <a href={`${p.imageUrl}?download=true`} className="underline" data-testid="manual-download">
              {t("jobs.publish.downloadImage")}
            </a>
          </li>
        )}
        <li>
          <a href={channelHome(p.channel as Channel, channel.pageUrl)} target="_blank" rel="noopener noreferrer" className="inline-flex items-center gap-1 underline">
            {t("jobs.publish.openPage", { channel: name })} <ExternalLink className="size-3.5" aria-hidden />
          </a>
        </li>
        <li className="flex flex-wrap items-end gap-2">
          <Field help="job.postUrl" label={t("jobs.publish.postUrl")} hint={t(`jobs.publish.postUrlHint.${p.channel}`)}>
            <Input type="url" value={props.url} onChange={(e) => props.setUrl(e.target.value)} data-testid="manual-url" />
          </Field>
          <Button size="sm" disabled={!props.url || props.marking} onClick={props.onMark} data-testid="manual-mark">
            {t("jobs.publish.markPosted")}
          </Button>
        </li>
      </ol>
    </div>
  );
}

function whoWrote(t: TFunction, p: JobPostView): string | undefined {
  if (p.textModel === "template") return t("jobs.publish.byTemplate");
  if (p.textModel) return t("jobs.publish.byAi", { model: p.textModel, prompt: p.textPromptVersion ?? "" });
  return p.textStatus === "Ready" ? t("jobs.publish.byPerson") : undefined;
}
