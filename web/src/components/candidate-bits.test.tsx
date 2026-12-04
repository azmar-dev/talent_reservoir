import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import type { ApplicantRow } from "@/api/candidates";
import { stars } from "@/api/candidates";
import { groupByStage } from "./applicants-board";
import { Highlighted } from "./candidate-bits";

describe("candidate display pieces", () => {
  it("renders highlights as text, never as HTML", () => {
    const { container } = render(
      <Highlighted segments={[{ text: "Senior ", match: false }, { text: "<b>Accountant</b>", match: true }]} />,
    );
    expect(container.querySelector("mark")?.textContent).toBe("<b>Accountant</b>");
    expect(container.querySelector("b")).toBeNull();
  });

  it("falls back to plain text without highlights", () => {
    render(<Highlighted segments={[]} fallback="Plain name" />);
    expect(screen.getByText("Plain name")).toBeInTheDocument();
  });

  it("shows ratings as stars", () => {
    expect(stars(3)).toBe("★★★☆☆");
    expect(stars(null)).toBe("");
    expect(stars(9)).toBe("★★★★★");
  });

  it("groups applicants by stage in pipeline order", () => {
    const row = (stage: string, id: string) => ({ applicationId: id, stage }) as unknown as ApplicantRow;
    const groups = groupByStage([row("Interview", "a"), row("New", "b"), row("Bogus", "c"), row("Interview", "d")]);
    expect(Object.keys(groups)).toEqual(["New", "Shortlisted", "Interview", "Offer", "Hired", "Rejected", "Withdrawn"]);
    expect(groups.Interview.map((r) => r.applicationId)).toEqual(["a", "d"]);
    expect(groups.New.map((r) => r.applicationId)).toEqual(["b", "c"]);
  });
});
