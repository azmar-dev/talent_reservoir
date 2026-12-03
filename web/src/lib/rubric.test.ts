import { describe, expect, it } from "vitest";
import { blankCriterion, changeKind, criterionErrors, moveCriterion, nextId, parseList, removeCriterion, setKnockout, totalWeight, updateCriterion, type Rubric } from "./rubric";

const rubric = (): Rubric => ({
  criteria: [
    { ...blankCriterion("skill", "c1"), value: "IFRS", importance: "must", weight: 3 },
    { ...blankCriterion("years_experience", "c2"), min: 5, importance: "must", weight: 2 },
    { ...blankCriterion("custom", "c4"), text: "Refinery work" },
  ],
  knockout: ["c1"],
});

describe("rubric helpers", () => {
  it("picks the first free id", () => {
    expect(nextId(rubric().criteria)).toBe("c3");
    expect(nextId([])).toBe("c1");
  });

  it("creates blank criteria with only the fields their kind uses", () => {
    expect(blankCriterion("education", "c1")).toEqual({ id: "c1", kind: "education", importance: "nice", weight: 1, minLevel: "Bachelor", fields: [] });
    expect(blankCriterion("custom", "c2")).toEqual({ id: "c2", kind: "custom", importance: "nice", weight: 1, text: "" });
    expect(changeKind({ ...blankCriterion("skill", "c9"), value: "x", importance: "must", weight: 4 }, "language")).toEqual({
      id: "c9",
      kind: "language",
      importance: "must",
      weight: 4,
      value: "",
      minLevel: "Professional",
    });
  });

  it("drops a knockout when its criterion stops being a must", () => {
    const r = updateCriterion(rubric(), "c1", { importance: "nice" });
    expect(r.knockout).toEqual([]);
  });

  it("only lets must criteria be knockouts", () => {
    expect(setKnockout(rubric(), "c4", true).knockout).toEqual(["c1"]);
    expect(setKnockout(rubric(), "c2", true).knockout).toEqual(["c1", "c2"]);
    expect(setKnockout(rubric(), "c1", false).knockout).toEqual([]);
  });

  it("removes a criterion together with its knockout and reorders", () => {
    expect(removeCriterion(rubric(), "c1")).toEqual({ criteria: rubric().criteria.slice(1), knockout: [] });
    expect(moveCriterion(rubric(), "c2", -1).criteria.map((c) => c.id)).toEqual(["c2", "c1", "c4"]);
    expect(moveCriterion(rubric(), "c1", -1)).toEqual(rubric());
  });

  it("parses lists separated by commas (Latin or Arabic) and semicolons", () => {
    expect(parseList(" Accounting, Finance ;Audit،  ")).toEqual(["Accounting", "Finance", "Audit"]);
  });

  it("maps server errors to a criterion's fields", () => {
    const errors = { "rubric.criteria[1].min": ["Years must be 0–50."], "rubric.criteria[0].fields[2]": ["Required."], "rubric.knockout": ["x"] };
    expect(criterionErrors(errors, 1)).toEqual({ min: "Years must be 0–50." });
    expect(criterionErrors(errors, 0)).toEqual({ fields: "Required." });
  });

  it("adds up weights", () => {
    expect(totalWeight(rubric())).toBe(6);
  });
});
