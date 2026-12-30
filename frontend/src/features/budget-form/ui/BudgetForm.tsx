import { Controller, useForm } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { useProfile } from '@/entities/profile'
import { useCategories } from '@/entities/category'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/shared/ui/select'
import { formatMonthLong } from '@/shared/lib/format'
import { useSubmitGuard } from '@/shared/lib/use-submit-guard'
import { budgetSchema, type BudgetFormValues } from '../model/budget-schema'

interface Props {
  /** In edit mode only the limit/currency are editable; category and period are fixed. */
  mode: 'create' | 'edit'
  defaultValues?: Partial<BudgetFormValues>
  submitting: boolean
  submitLabel: string
  error?: string | null
  onSubmit: (values: BudgetFormValues) => void
  onCancel: () => void
}

export function BudgetForm({
  mode,
  defaultValues,
  submitting,
  submitLabel,
  error,
  onSubmit,
  onCancel,
}: Props) {
  const guardSubmit = useSubmitGuard(submitting)
  const { data: categories } = useCategories()
  const { data: profile } = useProfile()
  const baseCurrency = profile?.currency ?? ''
  const now = new Date()
  const isEdit = mode === 'edit'

  const {
    register,
    control,
    handleSubmit,
    formState: { errors },
  } = useForm<BudgetFormValues>({
    resolver: zodResolver(budgetSchema),
    defaultValues: {
      categoryId: '',
      year: now.getFullYear(),
      month: now.getMonth() + 1,
      ...defaultValues,
      currency: baseCurrency,
    },
  })

  const yearOptions = [now.getFullYear() - 1, now.getFullYear(), now.getFullYear() + 1]

  return (
    <form onSubmit={handleSubmit((values) => guardSubmit(() => onSubmit({ ...values, currency: baseCurrency })))} className="space-y-4" noValidate>
      {/* Category */}
      <div className="space-y-1">
        <Label>Категория *</Label>
        <Controller
          control={control}
          name="categoryId"
          render={({ field }) => (
            <Select value={field.value || undefined} onValueChange={field.onChange} disabled={isEdit}>
              <SelectTrigger>
                <SelectValue placeholder="— выберите —" />
              </SelectTrigger>
              <SelectContent>
                {categories?.map((c) => (
                  <SelectItem key={c.id} value={c.id}>
                    {c.name}
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          )}
        />
        {errors.categoryId && (
          <p className="text-xs text-destructive">{errors.categoryId.message}</p>
        )}
      </div>

      <div className="grid grid-cols-2 gap-4">
        {/* Month */}
        <div className="space-y-1">
          <Label>Месяц *</Label>
          <Controller
            control={control}
            name="month"
            render={({ field }) => (
              <Select
                value={String(field.value)}
                onValueChange={(v) => field.onChange(Number(v))}
                disabled={isEdit}
              >
                <SelectTrigger>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {Array.from({ length: 12 }, (_, i) => i + 1).map((m) => (
                    <SelectItem key={m} value={String(m)}>
                      {formatMonthLong(now.getFullYear(), m).split(' ')[0]}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            )}
          />
        </div>

        {/* Year */}
        <div className="space-y-1">
          <Label>Год *</Label>
          <Controller
            control={control}
            name="year"
            render={({ field }) => (
              <Select
                value={String(field.value)}
                onValueChange={(v) => field.onChange(Number(v))}
                disabled={isEdit}
              >
                <SelectTrigger>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {yearOptions.map((y) => (
                    <SelectItem key={y} value={String(y)}>
                      {y}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            )}
          />
        </div>
      </div>

      <div className="grid grid-cols-2 gap-4">
        {/* Limit */}
        <div className="space-y-1">
          <Label>Лимит *</Label>
          <Input
            type="number"
            step="0.01"
            min="0.01"
            placeholder="0.00"
            {...register('limitAmount', { valueAsNumber: true })}
          />
          {errors.limitAmount && (
            <p className="text-xs text-destructive">{errors.limitAmount.message}</p>
          )}
        </div>

        {/* Currency */}
        <div className="space-y-1">
          <Label>Валюта *</Label>
          <Input value={baseCurrency} readOnly />
          {errors.currency && (
            <p className="text-xs text-destructive">{errors.currency.message}</p>
          )}
        </div>
      </div>

      {error && <p className="text-sm text-destructive">{error}</p>}

      <div className="flex justify-end gap-2 pt-2">
        <Button type="button" variant="outline" onClick={onCancel}>
          Отмена
        </Button>
        <Button type="submit" disabled={submitting || !profile}>
          {submitting ? 'Сохранение…' : submitLabel}
        </Button>
      </div>
    </form>
  )
}
