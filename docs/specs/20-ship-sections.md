# 20 Ship sections  (outline, finalise before M6)

**Purpose.** Carry out `AddSection`: plan, build and attach a section. **Project:** Automation `Jobs`. **Depends on:** 14, 17, 19. **Scopes:** `industry`, `ship`.

## Known from the catalog
Order: `get_build_plan` -> `plan_section {type_id, item_connector, section_id, connector_id, rotation}` -> `assign_builder {module_id}` -> `construct_planned_section {entry_id, module_id}` -> `start_job` on the section's recipe in that Builder
-> job ready -> `list_deliver_ports {module_id}` -> `deliver_section {module_id, port, item_connector, rotation}`.
A finished section is never collected into cargo. The plan is stored on the ship and survives a restart.
Refusals to show as they are: `CreationError_ConstructionSectionLimit`, `CreationError_ConstructionPastCritical` (load), `CreationError_ConstructionOverlap`, `BuildPlanFull`, `BuildPlanAssemblerNotReady`.

## Rules
1. The blueprint gives type and count, not a place. The app proposes the first free connector of the root section whose pose the game accepts; a section that the tier plan names is built and attached without a question (user, 19 Dec 2026); detaching always asks. The user may plan it in the game instead; then the app only builds it.
2. Materials: a goal from the section's recipe inputs, through the planner, like any other item. `steps` whose output is a section are run only by this unit, never by 14 alone.
3. An app restart continues from `get_build_plan` and `list_industry`.
4. Delivery is verified with `list_sections`.

## Unknown, settle before finalising
- Recipes named `Assembler - ...` (288, 290, 292, 328, 332) are listed on the starter's Emergency Printer. Can it build sections itself, or only a fitted Assembler?
- How `item_connector` and `rotation` relate to the hull; which section types bring thrust (the Exclave Mobility Extension 01 looks like one).
- Priority: low. The Wilderness ship already has thrust, a 349.8 m3 hold and a Leap. Sections matter for the Creche start and for a base bigger than one ship.

## Acceptance criteria (finalise later)
1. Sections in the tier plan are built and attached without a question. 2. Restart after each step continues without a second section. 3. A section limit refusal blocks the need with the game's reason.
