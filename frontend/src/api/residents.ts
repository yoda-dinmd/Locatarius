import { apiRequest } from "./client";

export type Resident = {
  id: string;
  firstName: string;
  lastName: string;
  email: string;
  apartmentId: string;
  apartment: string;
  role: "Resident";
  isActive: boolean;
  name: string;
  status: "Activ" | "Inactiv";
};

export type ApartmentOption = {
  id: string;
  apartment: string;
  building: string;
};

export type CreateResidentInput = {
  firstName: string;
  lastName: string;
  email: string;
  apartmentId: string;
  temporaryPassword: string;
  confirmPassword: string;
};

export type UpdateResidentInput = {
  firstName: string;
  lastName: string;
  email: string;
  apartmentId: string;
  isActive: boolean;
};

type ResidentDto = Omit<Resident, "name" | "status">;

function toResident(dto: ResidentDto): Resident {
  return {
    ...dto,
    name: `${dto.firstName} ${dto.lastName}`,
    status: dto.isActive ? "Activ" : "Inactiv",
  };
}

export async function fetchResidents(signal?: AbortSignal): Promise<Resident[]> {
  const residents = await apiRequest<ResidentDto[]>("/api/residents", { signal });
  return residents.map(toResident);
}

export function fetchApartments(signal?: AbortSignal): Promise<ApartmentOption[]> {
  return apiRequest<ApartmentOption[]>("/api/apartments", { signal });
}

export async function createResident(input: CreateResidentInput): Promise<Resident> {
  const resident = await apiRequest<ResidentDto>("/api/residents", {
    method: "POST",
    body: input,
  });
  return toResident(resident);
}

export async function updateResident(
  id: string,
  input: UpdateResidentInput,
): Promise<Resident> {
  const resident = await apiRequest<ResidentDto>(`/api/residents/${id}`, {
    method: "PUT",
    body: input,
  });
  return toResident(resident);
}

export function deactivateResident(id: string): Promise<void> {
  return apiRequest<void>(`/api/residents/${id}`, { method: "DELETE" });
}
