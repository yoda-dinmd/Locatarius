import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "../api/client";
import type { SessionUser } from "../auth/auth";
import Residents from "./Residents";

const residentApi = vi.hoisted(() => ({
  fetchResidents: vi.fn(),
  fetchApartments: vi.fn(),
  createResident: vi.fn(),
  updateResident: vi.fn(),
  deactivateResident: vi.fn(),
}));

vi.mock("../api/residents", () => residentApi);

const admin: SessionUser = {
  id: "10000000-0000-0000-0000-000000000001",
  name: "Victor Munteanu",
  email: "admin@example.test",
  role: "admin",
  mustChangePassword: false,
};

const apartments = [
  {
    id: "20000000-0000-0000-0000-000000000001",
    apartment: "12",
    building: "Bloc A",
  },
  {
    id: "20000000-0000-0000-0000-000000000002",
    apartment: "21",
    building: "Bloc B",
  },
];

const resident = {
  id: "30000000-0000-0000-0000-000000000001",
  firstName: "Maria",
  lastName: "Popescu",
  email: "maria@example.test",
  apartmentId: apartments[0].id,
  apartment: "12",
  role: "Resident" as const,
  isActive: true,
  name: "Maria Popescu",
  status: "Activ" as const,
};

function renderResidents() {
  return render(<Residents user={admin} />);
}

beforeEach(() => {
  window.history.replaceState(null, "", "/residents");
  residentApi.fetchResidents.mockResolvedValue([resident]);
  residentApi.fetchApartments.mockResolvedValue(apartments);
  residentApi.createResident.mockReset();
  residentApi.updateResident.mockReset();
  residentApi.deactivateResident.mockReset();
});

describe("Residents live directory", () => {
  it("loads residents and apartments in parallel and renders server fields", async () => {
    let residentsResolved = false;
    let apartmentsResolved = false;
    residentApi.fetchResidents.mockImplementation(async () => {
      await Promise.resolve();
      residentsResolved = true;
      return [resident];
    });
    residentApi.fetchApartments.mockImplementation(async () => {
      await Promise.resolve();
      apartmentsResolved = true;
      return apartments;
    });

    renderResidents();

    expect(screen.getByRole("status")).toHaveTextContent(
      "Se încarcă locatarii",
    );
    expect(residentApi.fetchResidents).toHaveBeenCalledOnce();
    expect(residentApi.fetchApartments).toHaveBeenCalledOnce();

    const row = await screen.findByRole("row", { name: /Maria Popescu/ });
    expect(residentsResolved).toBe(true);
    expect(apartmentsResolved).toBe(true);
    expect(within(row).getByText("Resident")).toBeInTheDocument();
    expect(within(row).getByText("Activ")).toBeInTheDocument();
    expect(within(row).getByText("12")).toBeInTheDocument();
  });

  it("shows an honest error without rendering demonstration residents", async () => {
    residentApi.fetchResidents.mockRejectedValue(
      new ApiError(500, "SERVER_ERROR", "Server unavailable."),
    );

    renderResidents();

    expect(await screen.findByRole("alert")).toHaveTextContent(
      "Lista locatarilor nu a putut fi încărcată",
    );
    expect(screen.queryByText("Maria Popescu")).not.toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("renders the empty state returned by the server", async () => {
    residentApi.fetchResidents.mockResolvedValue([]);

    renderResidents();

    expect(await screen.findByText("Nu există locatari")).toBeInTheDocument();
    expect(screen.queryByRole("table")).not.toBeInTheDocument();
  });

  it("creates a resident and appends the returned DTO to the table", async () => {
    const user = userEvent.setup();
    const created = {
      ...resident,
      id: "30000000-0000-0000-0000-000000000002",
      firstName: "Ana",
      lastName: "Rusu",
      email: "ana@example.test",
      apartmentId: apartments[1].id,
      apartment: "21",
      name: "Ana Rusu",
    };
    residentApi.createResident.mockResolvedValue(created);
    renderResidents();
    await screen.findByText("Maria Popescu");

    await user.click(screen.getByRole("button", { name: "Adaugă locatar" }));
    await user.type(screen.getByLabelText("Prenume"), "Ana");
    await user.type(screen.getByLabelText("Nume"), "Rusu");
    await user.type(screen.getByLabelText("Email"), "ana@example.test");
    await user.selectOptions(screen.getByLabelText("Apartament"), apartments[1].id);
    await user.type(screen.getByLabelText("Parolă temporară"), "TemporaryPass123!");
    await user.type(
      screen.getByLabelText("Confirmă parola temporară"),
      "TemporaryPass123!",
    );
    await user.click(
      screen.getByRole("button", { name: "Salvează locatarul" }),
    );

    const createdRow = await screen.findByRole("row", { name: /Ana Rusu/ });
    expect(within(createdRow).getByText("21")).toBeInTheDocument();
    expect(screen.queryByDisplayValue("TemporaryPass123!")).not.toBeInTheDocument();
  });

  it("pre-fills edit data, omits passwords, and replaces the updated row", async () => {
    const user = userEvent.setup();
    residentApi.updateResident.mockResolvedValue({
      ...resident,
      firstName: "Mariana",
      isActive: false,
      name: "Mariana Popescu",
      status: "Inactiv",
    });
    renderResidents();
    await screen.findByText("Maria Popescu");

    await user.click(
      screen.getByRole("button", { name: "Editează Maria Popescu" }),
    );

    expect(screen.getByDisplayValue("Maria")).toBeInTheDocument();
    expect(screen.getByDisplayValue("maria@example.test")).toBeInTheDocument();
    expect(screen.queryByLabelText("Parolă temporară")).not.toBeInTheDocument();
    await user.clear(screen.getByLabelText("Prenume"));
    await user.type(screen.getByLabelText("Prenume"), "Mariana");
    await user.selectOptions(screen.getByLabelText("Stare cont"), "false");
    await user.click(
      screen.getByRole("button", { name: "Salvează modificările" }),
    );

    const updatedRow = await screen.findByRole("row", {
      name: /Mariana Popescu/,
    });
    expect(within(updatedRow).getByText("Inactiv")).toBeInTheDocument();
    expect(screen.queryByText("Maria Popescu")).not.toBeInTheDocument();
  });

  it("deactivates once and marks the resident inactive after success", async () => {
    const user = userEvent.setup();
    let resolveDeactivate: () => void = () => {};
    residentApi.deactivateResident.mockReturnValue(
      new Promise<void>((resolve) => {
        resolveDeactivate = resolve;
      }),
    );
    renderResidents();
    await screen.findByText("Maria Popescu");

    await user.click(
      screen.getByRole("button", { name: "Șterge Maria Popescu" }),
    );
    const confirm = screen.getByRole("button", { name: "Dezactivează" });
    await user.click(confirm);
    await user.click(confirm);

    expect(residentApi.deactivateResident).toHaveBeenCalledOnce();
    expect(confirm).toBeDisabled();
    resolveDeactivate();

    await waitFor(() =>
      expect(screen.queryByRole("dialog")).not.toBeInTheDocument(),
    );
    const row = screen.getByRole("row", { name: /Maria Popescu/ });
    expect(within(row).getByText("Inactiv")).toBeInTheDocument();
  });

  it("redirects an expired administrator session to login", async () => {
    residentApi.fetchResidents.mockRejectedValue(
      new ApiError(401, "UNAUTHENTICATED", "Authentication required."),
    );

    renderResidents();

    await waitFor(() => expect(window.location.pathname).toBe("/"));
  });
});
