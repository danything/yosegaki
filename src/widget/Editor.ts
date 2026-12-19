import { attr, cls, h, place, text } from "./dom";
import type { Store } from "./store";
import { Challenge, loadTurnstile } from "./turnstile";
import type { Author } from "./types";

export interface EditorProps {
  /** 返信先。トップレベルなら null */
  parentId?: number | null;
  parentName?: string;
  /** 編集モードのときの対象 id */
  editId?: number | null;
  initial?: string;
  onclose?: () => void;
}

interface EditorState {
  body: string;
  previewing: boolean;
  previewHtml: string;
  sending: boolean;
  verifying: boolean;
  error: string;
  notice: string;
}

/** 投稿欄。トップレベル・返信・編集で共通 */
export class Editor {
  readonly el: HTMLFormElement;
  private parentId: number | null;
  private editId: number | null;
  private isEdit: boolean;
  private onclose?: () => void;

  private body: string;
  private previewing = false;
  private previewHtml = "";
  private sending = false;
  private verifying = false;
  private error = "";
  private notice = "";
  private challenge: Promise<Challenge> | null = null;
  private destroyed = false;

  private fields: HTMLDivElement | null = null;
  private inputs: [keyof Author, HTMLInputElement][] = [];
  private hp: HTMLInputElement;
  private textarea: HTMLTextAreaElement;
  private preview: HTMLDivElement;
  private turnstileEl: HTMLDivElement;
  private foot: HTMLDivElement;
  private check: HTMLLabelElement;
  private notify: HTMLInputElement;
  private spacer = h("span", { class: "ysg-spacer" });
  private errorEl = h("span", { class: "ysg-error" });
  private noticeEl = h("span", { class: "ysg-notice" });
  private previewBtn: HTMLButtonElement;
  private cancelBtn: HTMLButtonElement | null = null;
  private submitBtn: HTMLButtonElement;

  constructor(
    private store: Store,
    props: EditorProps = {},
  ) {
    this.parentId = props.parentId ?? null;
    this.editId = props.editId ?? null;
    this.isEdit = this.editId !== null;
    this.onclose = props.onclose;
    this.body = props.initial ?? "";
    const t = store.t;
    const small = this.parentId !== null || this.isEdit;

    if (!this.isEdit) {
      const field = (
        key: "name" | "email" | "website",
        type: string,
        placeholder: string,
        max: number,
        autocomplete: string,
        required = false,
      ) => {
        const input = h("input", {
          class: "ysg-input",
          type,
          placeholder,
          required,
          maxlength: max,
          autocomplete,
          oninput: () => store.setAuthor({ [key]: input.value }),
          onchange: () => store.saveAuthor(),
        });
        this.inputs.push([key, input]);
        return input;
      };
      this.fields = h(
        "div",
        { class: "ysg-fields" },
        field("name", "text", t.name, 50, "nickname", true),
        " ",
        field("email", "email", t.email, 254, "email"),
        " ",
        field("website", "url", t.website, 200, "url"),
      );
    }
    // ハニーポット。人間には見えない
    this.hp = h("input", {
      class: "ysg-hp",
      type: "text",
      name: "hp",
      tabindex: "-1",
      autocomplete: "off",
      "aria-hidden": "true",
      style: "position:absolute;left:-9999px;width:1px;height:1px;opacity:0",
    });
    this.textarea = h("textarea", {
      class: "ysg-textarea",
      rows: small ? 3 : 4,
      placeholder:
        this.parentId !== null
          ? t.replyPlaceholder(props.parentName ?? "")
          : t.placeholder,
      oninput: () => {
        this.body = this.textarea.value;
        store.changed();
      },
      onkeydown: (ev: KeyboardEvent) => {
        if ((ev.ctrlKey || ev.metaKey) && ev.key === "Enter") this.submit(ev);
      },
    });
    this.textarea.value = this.body;
    this.preview = h("div", { class: "ysg-preview ysg-body" });
    this.turnstileEl = h("div", { class: "ysg-turnstile" });
    this.notify = h("input", {
      type: "checkbox",
      onchange: () => {
        store.setAuthor({ notify: this.notify.checked });
        store.saveAuthor();
      },
    });
    this.check = h(
      "label",
      { class: "ysg-check" },
      this.notify,
      ` ${t.notifyReply}`,
    );
    this.previewBtn = h("button", {
      type: "button",
      class: "ysg-btn",
      onclick: () => this.togglePreview(),
    });
    if (small) {
      this.cancelBtn = h(
        "button",
        { type: "button", class: "ysg-btn", onclick: () => this.onclose?.() },
        t.cancel,
      );
    }
    this.submitBtn = h("button", {
      type: "submit",
      class: "ysg-btn ysg-btn-primary",
    });
    this.foot = h("div", { class: "ysg-editor-foot" });
    this.el = h("form", {
      onsubmit: (ev: Event) => this.submit(ev),
      // Turnstile は投稿欄に触れたときに初めて読む
      onfocusin: () => this.warmUp(),
    });
    this.update();
    if (small) this.focusLater();
  }

  private get siteKey(): string {
    return this.isEdit ? "" : (this.store.config?.turnstile_site_key ?? "");
  }

  update(): void {
    const { store, previewing } = this;
    const t = store.t;
    cls(this.el, "ysg-editor", {
      "ysg-editor-reply": this.parentId !== null,
      "ysg-editor-edit": this.isEdit,
    });
    const author = store.author;
    for (const [key, input] of this.inputs) {
      const v = String(author[key] ?? "");
      if (input.value !== v) input.value = v;
    }
    if (this.textarea.value !== this.body) this.textarea.value = this.body;
    attr(this.textarea, "maxlength", store.config?.max_length ?? 4000);
    const siteKey = this.siteKey;
    const showCheck =
      !this.isEdit && !!store.config?.notify_by_email && !!author.email;
    this.notify.checked = author.notify;
    text(this.errorEl, this.error);
    text(this.noticeEl, this.notice);
    text(this.previewBtn, previewing ? t.write : t.preview);
    attr(this.submitBtn, "disabled", this.sending || !this.body.trim());
    text(
      this.submitBtn,
      this.verifying
        ? t.verifying
        : this.sending
          ? t.sending
          : this.isEdit
            ? t.save
            : t.submit,
    );
    place(this.foot, [
      showCheck && this.check,
      this.spacer,
      this.error && this.errorEl,
      this.notice && this.noticeEl,
      this.previewBtn,
      this.cancelBtn,
      this.submitBtn,
    ]);
    place(this.el, [
      this.fields,
      this.hp,
      previewing ? this.preview : this.textarea,
      siteKey && this.turnstileEl,
      this.foot,
    ]);
  }

  destroy(): void {
    this.destroyed = true;
    this.challenge?.then((c) => c.remove()).catch(() => {});
    this.challenge = null;
  }

  private focusLater(): void {
    queueMicrotask(() => {
      if (!this.destroyed) this.textarea.focus();
    });
  }

  private set(patch: Partial<EditorState>): void {
    Object.assign(this, patch);
    this.store.changed();
  }

  // Turnstile は編集以外の投稿欄に 1 つずつ置く。ページを開いただけでは読まず、
  // 投稿欄に触れたとき (focusin) か送信のときに初めて Cloudflare のスクリプトを取りに行く
  private ensureChallenge(): Promise<Challenge> | null {
    const el = this.turnstileEl;
    const key = this.siteKey;
    if (!key || !el.isConnected) return null;
    // 自前の turnstile.ts は小さいので本体に入れておく。別チャンクにすると、デプロイを
    // 挟んで古い本体が使われたときに見つからず、投稿できなくなる
    this.challenge ??= loadTurnstile()
      .then((api) => {
        if (this.destroyed) throw new Error("editor closed");
        return new Challenge(api, el, key, this.store.lang);
      })
      .catch((e) => {
        // 次に触れたとき・送信のときに取り直す
        this.challenge = null;
        throw e;
      });
    return this.challenge;
  }

  private warmUp(): void {
    this.ensureChallenge()?.catch((e) =>
      console.warn("[yosegaki] turnstile", e),
    );
  }

  private async resetChallenge(): Promise<void> {
    try {
      (await this.challenge)?.reset();
    } catch {}
  }

  private async togglePreview(): Promise<void> {
    if (this.previewing) {
      this.set({ previewing: false });
      if (this.parentId !== null || this.isEdit) this.focusLater();
      return;
    }
    try {
      const html = this.body.trim() ? await this.store.preview(this.body) : "";
      if (html) this.preview.innerHTML = html;
      else
        this.preview.replaceChildren(
          h("p", { class: "ysg-muted" }, this.store.t.previewEmpty),
        );
      this.set({ previewHtml: html, previewing: true });
    } catch (e) {
      this.set({ error: this.store.message(e) });
    }
  }

  private async submit(ev: Event): Promise<void> {
    ev.preventDefault();
    if (this.sending) return;
    const { store } = this;
    const t = store.t;
    this.set({ error: "", notice: "" });
    if (this.hp.value) {
      // bot 用の罠が埋まっている。人間なら空
      this.set({ body: "" });
      return;
    }
    if (!this.body.trim()) return;
    const body = this.body;
    this.set({ sending: true });
    try {
      if (this.editId !== null) {
        await store.edit(this.editId, body);
        this.onclose?.();
      } else {
        let token: string | undefined;
        if (this.siteKey) {
          this.set({ verifying: true });
          try {
            const c = await this.ensureChallenge();
            if (!c) throw new Error("turnstile unavailable");
            token = await c.token();
          } catch {
            throw new Error(t.verifyFailed);
          } finally {
            this.set({ verifying: false });
          }
        }
        const c = await store.post(body, this.parentId, token);
        this.resetChallenge();
        this.set({ body: "", previewing: false });
        if (c.status === "pending") this.set({ notice: t.pendingNote });
        if (this.parentId !== null) this.onclose?.();
      }
    } catch (e) {
      // トークンは使い捨てなので、失敗したら次の送信のために捨てる
      this.resetChallenge();
      this.set({
        error:
          e instanceof Error && !("status" in e) ? e.message : store.message(e),
      });
    } finally {
      this.set({ sending: false });
    }
  }
}
